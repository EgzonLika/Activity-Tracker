using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Media;
using System.Media;


namespace FocusHUD
{
    public partial class MainWindow : Window
    {
        private DispatcherTimer _timer;

        // ===== Tracking state (Task C) =====
        private readonly Dictionary<string, TimeSpan> _totals = new();
        private string? _currentKey = null;
        private DateTime _currentStart;
        private bool _expanded = true;
        private const double EXPANDED_HEIGHT = 80;
        private const double COLLAPSED_HEIGHT = 28;
        private double EXPANDED_WIDTH = SystemParameters.PrimaryScreenWidth;
        private const double COLLAPSED_WIDTH = 50;
        private const double EXPANDED_LEFT = 0;
        private const double COLLAPSED_LEFT = 750;
        private const uint IDLE_THRESHOLD_MS = 60_000; // 60 seconds
        private static readonly TimeSpan YT_SESSION_LIMIT = TimeSpan.FromMinutes(20);
        private static readonly TimeSpan WARN_COOLDOWN = TimeSpan.FromSeconds(30);
        private DateTime _lastWarnTime = DateTime.MinValue;
        private bool _isShaking = false;

        private const string NORMAL_BG = "#DD111111";
        private const string WARN_BG = "#DD8B1E1E"; // reddish
        private static readonly Brush NormalBrush =
            new SolidColorBrush((Color)ColorConverter.ConvertFromString(NORMAL_BG));

        private static readonly Brush WarnBrush =
            new SolidColorBrush((Color)ColorConverter.ConvertFromString(WARN_BG));




        // ===== Win32 imports =====
        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextLength(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [StructLayout(LayoutKind.Sequential)]
        private struct LASTINPUTINFO
        {
            public uint cbSize;
            public uint dwTime;
        }

        [DllImport("user32.dll")]
        private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

        public MainWindow()
        {
            InitializeComponent();
            ToggleButton.Click += ToggleButton_Click;
            Height = EXPANDED_HEIGHT;

            Top = 0;
            Left = 0;
            Width = SystemParameters.PrimaryScreenWidth;
            // ===== Warning settings =====

            _currentStart = DateTime.Now;

            _timer = new DispatcherTimer();
            _timer.Interval = TimeSpan.FromSeconds(1);
            _timer.Tick += Timer_Tick;
            _timer.Start();

            Slot1.Text = "Top 4 loading…";
            Slot2.Text = "";
            Slot3.Text = "";
            Slot4.Text = "";
        }
        private async System.Threading.Tasks.Task WarnShakeAsync()
        {
            _isShaking = true;
            SystemSounds.Beep.Play();

            try
            {
                // Flash background quickly
                RootGrid.Background = WarnBrush;
                await Task.Delay(120);
                RootGrid.Background = NormalBrush;


                // Shake window: small offsets left/right
                // NOTE: this uses the stored _baseLeft/_baseTop
                for (int i = 0; i < 10; i++)
                {
                    Left = EXPANDED_LEFT + (i % 2 == 0 ? 10 : -10);
                    Top = 0 + (i % 2 == 0 ? 2 : -2);

                    await System.Threading.Tasks.Task.Delay(25);
                }

                // Restore exact position
                Left = EXPANDED_LEFT;
                Top = 0;
            }
            finally
            {
                _isShaking = false;
            }
        }
        private void ToggleButton_Click(object sender, RoutedEventArgs e)
        {
            _expanded = !_expanded;

            ContentPanel.Visibility = _expanded ? Visibility.Visible : Visibility.Collapsed;
            Height = _expanded ? EXPANDED_HEIGHT : COLLAPSED_HEIGHT;
            Width = _expanded ? EXPANDED_WIDTH : COLLAPSED_WIDTH;
            Left = _expanded ? EXPANDED_LEFT : COLLAPSED_LEFT;

            ToggleButton.Content = _expanded ? "▼" : "▲";
        }
        private static uint GetIdleMilliseconds()
        {
            var lii = new LASTINPUTINFO();
            lii.cbSize = (uint)Marshal.SizeOf(typeof(LASTINPUTINFO));

            if (!GetLastInputInfo(ref lii))
                return 0;

            // Environment.TickCount is ms since system started (wraps around sometimes, but ok for our use)
            uint now = unchecked((uint)Environment.TickCount);
            return now - lii.dwTime;
        }


        private void Timer_Tick(object? sender, EventArgs e)
        {
            var now = DateTime.Now;

            var (proc, title) = GetActiveWindowInfo();
            string newKey = GetActivityKey(proc, title);
            uint idleMs = GetIdleMilliseconds();
            bool isIdle = idleMs >= IDLE_THRESHOLD_MS;

            if (isIdle && newKey != "YouTube")
            {
                newKey = "Idle";
            }

            // 1) Initialize current key
            if (_currentKey == null)
            {
                _currentKey = newKey;
                _currentStart = now;
            }
            // 2) If activity changed, close previous session
            else if (newKey != _currentKey)
            {
                var session = now - _currentStart;
                AddTime(_currentKey, session);

                _currentKey = newKey;
                _currentStart = now;
            }
            if (_currentKey == "YouTube")
            {
                var sessionDuration = now - _currentStart;
                var canWarnAgain = (now - _lastWarnTime) >= WARN_COOLDOWN;

                if (sessionDuration >= YT_SESSION_LIMIT && canWarnAgain && !_isShaking)
                {
                    _lastWarnTime = now;
                    _ = WarnShakeAsync(); // fire-and-forget
                }
            }

            // 3) Build snapshot totals + running session
            var snapshot = BuildSnapshot(now);

            // 4) Display top 3
            Slot1.Text = snapshot.Count > 0 ? FormatEntry(1, snapshot[0]) : "1) —";
            Slot2.Text = snapshot.Count > 1 ? FormatEntry(2, snapshot[1]) : "2) —";
            Slot3.Text = snapshot.Count > 2 ? FormatEntry(3, snapshot[2]) : "3) —";
            Slot4.Text = snapshot.Count > 3 ? FormatEntry(4, snapshot[3]) : "4) —";
        }

        private void AddTime(string key, TimeSpan delta)
        {
            if (delta.TotalMilliseconds <= 0) return;

            if (!_totals.ContainsKey(key))
                _totals[key] = TimeSpan.Zero;

            _totals[key] += delta;
        }


        private List<(string Key, TimeSpan Time)> BuildSnapshot(DateTime now)
        {
            var list = new List<(string Key, TimeSpan Time)>();

            foreach (var kv in _totals)
                list.Add((kv.Key, kv.Value));

            if (_currentKey != null)
            {
                var running = now - _currentStart;
                var baseTime = _totals.ContainsKey(_currentKey) ? _totals[_currentKey] : TimeSpan.Zero;

                // merge current key into list
                bool found = false;
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i].Key == _currentKey)
                    {
                        list[i] = (_currentKey, baseTime + running);
                        found = true;
                        break;
                    }
                }
                if (!found)
                    list.Add((_currentKey, baseTime + running));
            }

            list.Sort((a, b) => b.Time.CompareTo(a.Time));

            // Keep only top 3 for efficiency
            if (list.Count > 4) list.RemoveRange(4, list.Count - 4);

            return list;
        }

        private static string FormatEntry(int rank, (string Key, TimeSpan Time) entry)
        {
            return $"{rank}) {entry.Key} — {FormatTime(entry.Time)}";
        }

        private static string FormatTime(TimeSpan t)
        {
            // show mm:ss up to 59:59, then show hh:mm:ss
            if (t.TotalHours >= 1)
                return $"{(int)t.TotalHours:D2}:{t.Minutes:D2}:{t.Seconds:D2}";
            return $"{t.Minutes:D2}:{t.Seconds:D2}";
        }

        // ===== Active window info =====
        private static (string? processName, string? windowTitle) GetActiveWindowInfo()
        {
            IntPtr handle = GetForegroundWindow();
            if (handle == IntPtr.Zero)
                return (null, null);

            int length = GetWindowTextLength(handle);
            var sb = new StringBuilder(length + 1); // +1 matters
            GetWindowText(handle, sb, sb.Capacity);
            string title = sb.ToString();

            GetWindowThreadProcessId(handle, out uint pid);

            string processName;
            try
            {
                processName = Process.GetProcessById((int)pid).ProcessName;
            }
            catch
            {
                processName = "Unknown";
            }

            return (processName, title);
        }

        // ===== Classification =====
        private static string GetActivityKey(string? processName, string? windowTitle)
        {
            if (string.IsNullOrEmpty(processName))
                return "Unknown";

            string proc = processName.ToLowerInvariant();
            string title = windowTitle?.ToLowerInvariant() ?? "";

            bool isBrowser = proc == "chrome" || proc == "msedge" || proc == "firefox";

            if (isBrowser)
            {
                if (title.Contains("youtube"))
                    return "YouTube";

                // add more later (netflix, udemy, github, etc.)
                return "Browser";
            }

            if (proc.Contains("code"))
                return "VS Code";

            if (proc.Contains("devenv"))
                return "Visual Studio";

            return processName;
        }
    }
}
