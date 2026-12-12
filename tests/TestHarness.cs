using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows.Input;
using System.Windows.Threading;
using HS_Reconnector.Core;
using HS_Reconnector.LogHandler;
using HS_Reconnector.Native;

class TestHarness
{
    static int failures;

    sealed class FakeSink : ILogEndpointSink
    {
        public string Address;
        public ushort Port;
        public bool Unsupported;
        public int ClearedCount;
        public Action OnInitialEndpoint;

        public bool SetRemoteEndpoint(string address, ushort port, string source)
        {
            System.Net.IPAddress parsed;
            if (!System.Net.IPAddress.TryParse(address, out parsed)
                || parsed.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork
                || port == 0)
            {
                Address = null;
                Port = 0;
                Unsupported = true;
                return false;
            }
            if (source == "initial log scan")
                OnInitialEndpoint?.Invoke();
            Address = parsed.ToString();
            Port = port;
            Unsupported = false;
            return true;
        }

        public void ClearRemoteEndpointForMatchEnd(string reason)
        {
            Address = null;
            Port = 0;
            Unsupported = false;
            ClearedCount++;
        }
    }

    static void Check(bool ok, string msg)
    {
        if (!ok) throw new Exception(msg);
    }

    static void Test(string name, Action action)
    {
        try
        {
            action();
            Console.WriteLine("PASS " + name);
        }
        catch (Exception ex)
        {
            failures++;
            Console.WriteLine("FAIL " + name + ": " + ex.GetBaseException().Message);
        }
    }

    [STAThread]
    static int Main()
    {
        AppLogger.DisableFileLogging = true;
        Test("parses real Hearthstone GotoGameServe line with leading space after =", () =>
        {
            var sink = new FakeSink();
            var handler = new ConnectionLogHandler();
            handler.Handle("I 23:10:14.3149554 [GameNetLogger] Network.GotoGameServe() - address= 198.51.100.42:1119, game=10001", sink);
            Check(sink.Address == "198.51.100.42" && sink.Port == 1119 && !sink.Unsupported, "endpoint not parsed");
        });

        Test("unbracketed IPv6 log entry invalidates cached IPv4", () =>
        {
            CheckUnsupportedEndpoint("2001:db8::1:1119");
        });

        Test("port 0 log entry invalidates cached IPv4", () =>
        {
            CheckUnsupportedEndpoint("203.0.113.20:0");
        });

        Test("bracketed IPv6 endpoint preserves port and invalidates IPv4", () =>
        {
            var handler = new ConnectionLogHandler();
            Check(handler.TryExtractEndpoint("Network.GotoGameServe() address=[2001:db8::1]:3724",
                out var host, out var port) && host == "2001:db8::1" && port == 3724, "bracketed IPv6 parsing failed");
            CheckUnsupportedEndpoint("[2001:db8::1]:3724");
        });

        Test("EndGameScreen clears active endpoint", () =>
        {
            var sink = new FakeSink();
            var handler = new ConnectionLogHandler();
            handler.Handle("Network.GotoGameServe() address=203.0.113.10:1119", sink);
            handler.Handle("I 23:38:28.7577792 [GameNetLogger] Network.DisconnectFromGameServer() - Reason: EndGameScreen ", sink);
            Check(sink.Address == null && sink.ClearedCount == 1, "match end did not clear endpoint");
        });

        Test("initial scan ignores EndGameScreen-ended match", () =>
        {
            var text = "Network.GotoGameServe() address=203.0.113.10:1119\nNetwork.DisconnectFromGameServer() - Reason: EndGameScreen\n";
            using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(text)))
            {
                var found = LogWatcher.TryFindLatestEndpointWithEvent(stream, stream.Length, new ConnectionLogHandler(),
                    out _, out _, out var ended, out _, out _);
                Check(!found && ended, "ended match endpoint should not be selected");
            }
        });

        Test("initial scan ignores unterminated line and stops at unbracketed IPv6", () =>
        {
            var text = "Network.GotoGameServe() address=203.0.113.10:1119\nNetwork.GotoGameServe() address=2001:db8::1:1119\nNetwork.GotoGameServe() address=203.0.113.20:1";
            using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(text)))
            {
                var found = LogWatcher.TryFindLatestEndpointWithEvent(stream, stream.Length, new ConnectionLogHandler(),
                    out var host, out var port, out _, out _, out _);
                Check(found && host == "2001:db8::1" && port == 1119, "scan fell back past IPv6");
            }
        });

        Test("stream reader completes partial line and recovers from truncation", () =>
        {
            var path = Path.GetTempFileName();
            try
            {
                File.WriteAllText(path, "Network.GotoGameServe() address=203.0.113.20:1", new UTF8Encoding(false));
                using (var reader = new LogReader(path))
                {
                    string lastLine = null;
                    reader.OnNewLine += x => lastLine = x;
                    var readMethod = typeof(LogReader).GetMethod("ReadAvailableLines", BindingFlags.NonPublic | BindingFlags.Instance);
                    readMethod.Invoke(reader, null);
                    Check(lastLine == null, "partial line emitted prematurely");
                    File.AppendAllText(path, "119 padding-before-truncation\n", new UTF8Encoding(false));
                    readMethod.Invoke(reader, null);
                    Check(lastLine != null && lastLine.Contains(":1119"), "completed line missed");

                    // Truncate file to shorter length and write a fresh line
                    File.WriteAllText(path, "Network.GotoGameServe() address=203.0.113.30:1119\n", new UTF8Encoding(false));
                    readMethod.Invoke(reader, null);
                    Check(lastLine != null && lastLine.Contains("203.0.113.30:1119"), "truncated file not re-read");
                }
            }
            finally { File.Delete(path); }
        });

        Test("log overwrite to >= old length resets endpoint and reads from start", () =>
        {
            var path = Path.GetTempFileName();
            try
            {
                File.WriteAllText(path, "Network.GotoGameServe() address=203.0.113.10:1119\n", new UTF8Encoding(false));
                var sink = new FakeSink();
                var handler = new ConnectionLogHandler();
                using (var reader = new LogReader(path))
                {
                    var resetFired = false;
                    reader.OnReset += () =>
                    {
                        resetFired = true;
                        sink.ClearRemoteEndpointForMatchEnd("log reset");
                    };
                    reader.OnNewLine += line => handler.Handle(line, sink);

                    var readMethod = typeof(LogReader).GetMethod("ReadAvailableLines", BindingFlags.NonPublic | BindingFlags.Instance);
                    readMethod.Invoke(reader, null);
                    Check(sink.Address == "203.0.113.10" && sink.Port == 1119, "initial endpoint not read");

                    // Overwrite with a LARGER file whose new endpoint is near byte 0 (below old offset)
                    var padding = new string('x', 200);
                    File.WriteAllText(path, "Network.GotoGameServe() address=203.0.113.99:3724\n" + padding + "\n", new UTF8Encoding(false));
                    readMethod.Invoke(reader, null);
                    Check(resetFired, "OnReset not fired on >= length overwrite");
                    Check(sink.Address == "203.0.113.99" && sink.Port == 3724, "new endpoint at start of overwritten file missed");

                    // Overwrite with a file containing NO match endpoint: old endpoint must remain cleared
                    File.WriteAllText(path, "I 00:00:01.0000000 Fresh session without match\n" + padding + "\n", new UTF8Encoding(false));
                    readMethod.Invoke(reader, null);
                    Check(sink.Address == null && sink.Port == 0, "stale endpoint survived log overwrite without match");
                }
            }
            finally { File.Delete(path); }
        });

        Test("timestamp-only change does not replay a large log", () =>
        {
            var path = Path.GetTempFileName();
            try
            {
                const long size = 17 * 1024 * 1024;
                using (var stream = File.OpenWrite(path))
                    stream.SetLength(size);
                using (var reader = new LogReader(path, size))
                {
                    typeof(LogReader).GetField("offset", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(reader, size);
                    var resets = 0;
                    reader.OnReset += () => resets++;
                    var read = typeof(LogReader).GetMethod("ReadAvailableLines", BindingFlags.NonPublic | BindingFlags.Instance);
                    read.Invoke(reader, null);
                    File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddSeconds(5));
                    read.Invoke(reader, null);
                    Check(resets == 0, "timestamp change reset the reader");
                }
            }
            finally { File.Delete(path); }
        });

        Test("same-length middle overwrite and file replacement reset and re-read endpoint", () =>
        {
            var path = Path.GetTempFileName();
            try
            {
                var head = new string('H', 600) + "\n";
                var tail = new string('T', 600) + "\n";
                var lineA = "Network.GotoGameServe() address=203.0.113.10:1119\n";
                var lineB = "Network.GotoGameServe() address=203.0.113.20:3724\n";
                var lineBlank = new string('X', lineA.Length - 1) + "\n";
                Check(lineA.Length == lineB.Length && lineA.Length == lineBlank.Length, "test lines must match length");

                File.WriteAllText(path, head + lineA + tail, new UTF8Encoding(false));
                var sink = new FakeSink();
                var handler = new ConnectionLogHandler();
                using (var reader = new LogReader(path))
                {
                    var resetCount = 0;
                    reader.OnReset += () =>
                    {
                        resetCount++;
                        sink.ClearRemoteEndpointForMatchEnd("log reset");
                    };
                    reader.OnNewLine += line => handler.Handle(line, sink);

                    var readMethod = typeof(LogReader).GetMethod("ReadAvailableLines", BindingFlags.NonPublic | BindingFlags.Instance);
                    readMethod.Invoke(reader, null);
                    Check(sink.Address == "203.0.113.10" && sink.Port == 1119, "initial endpoint not read");

                    // 1. Same-length overwrite changing only the middle line (even with preserved head/tail 600B)
                    Thread.Sleep(25);
                    File.WriteAllText(path, head + lineB + tail, new UTF8Encoding(false));
                    readMethod.Invoke(reader, null);
                    Check(resetCount == 1, "same-length middle overwrite did not reset");
                    Check(sink.Address == "203.0.113.20" && sink.Port == 3724, "new middle endpoint not picked up");

                    // 2. Overwrite in place WITH growth while head/tail around old offset look valid, modifying matched line
                    File.WriteAllText(path, head + lineBlank + tail + "extra_growth_bytes\n", new UTF8Encoding(false));
                    readMethod.Invoke(reader, null);
                    Check(resetCount == 2, "in-place middle overwrite with growth did not reset");
                    Check(sink.Address == null && sink.Port == 0, "cleared middle endpoint survived");

                    // 3. Atomic file replacement at same path with identical content & timestamp
                    File.WriteAllText(path, head + lineA + tail, new UTF8Encoding(false));
                    readMethod.Invoke(reader, null);
                    var countBeforeReplace = resetCount;
                    var replacement = path + ".new";
                    File.WriteAllText(replacement, head + lineA + tail, new UTF8Encoding(false));
                    File.SetLastWriteTimeUtc(replacement, File.GetLastWriteTimeUtc(path));
                    File.Replace(replacement, path, null);
                    readMethod.Invoke(reader, null);
                    Check(resetCount == countBeforeReplace + 1, "file replacement with identical bytes did not reset");
                    Check(sink.Address == "203.0.113.10" && sink.Port == 1119, "re-read after file replacement failed");
                }
            }
            finally { File.Delete(path); }
        });

        Test("watcher re-reads a log replaced between initial scan and live reader", () =>
        {
            var path = Path.GetTempFileName();
            var replacement = path + ".new";
            try
            {
                var endpoint = "Network.GotoGameServe() address=203.0.113.10:1119\n";
                var matchEnd = "Network.DisconnectFromGameServer() Reason: EndGameScreen\n";
                var previousLog = endpoint + new string('x', matchEnd.Length - 1) + "\n";
                File.WriteAllText(path, previousLog, new UTF8Encoding(false));
                File.WriteAllText(replacement, endpoint + matchEnd, new UTF8Encoding(false));
                File.SetLastWriteTimeUtc(replacement, File.GetLastWriteTimeUtc(path));

                var sink = new FakeSink
                {
                    OnInitialEndpoint = () => File.Replace(replacement, path, null)
                };
                using (var watcher = new LogWatcher(sink, path))
                {
                    Check(watcher.StartAsync().GetAwaiter().GetResult(), "watcher failed to start");
                    Check(SpinWait.SpinUntil(() => Volatile.Read(ref sink.ClearedCount) == 2, 3000),
                        "replacement was not reset and read through match end");
                    Check(sink.Address == null, "finished match left a stale endpoint");
                }
            }
            finally
            {
                File.Delete(replacement);
                File.Delete(path);
            }
        });

        Test("watcher rejects missing log file", () =>
        {
            var sink = new FakeSink();
            using (var watcher = new LogWatcher(sink, Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".log")))
            {
                Check(!watcher.StartAsync().GetAwaiter().GetResult(), "missing file should fail startup");
            }
        });

        Test("settings normalize clamps bounds and rejects F12", () =>
        {
            var s = new AppSettings
            {
                ReconnectCooldownSeconds = 99,
                DisconnectTimeoutSeconds = 1,
                OverlayOpacityPercent = 1,
                OverlayBackgroundOpacityPercent = -5,
                OverlayScalePercent = 999,
                Hotkey = Key.F12,
                HotkeyModifiers = HotkeyModifiers.Control
            };
            s.Normalize();
            Check(s.ReconnectCooldownSeconds == 10 && s.DisconnectTimeoutSeconds == 5, "timers not clamped");
            Check(s.OverlayOpacityPercent == 15 && s.OverlayBackgroundOpacityPercent == 0 && s.OverlayScalePercent == 150, "overlay bounds not clamped");
            Check(s.Hotkey == Key.F10 && s.HotkeyModifiers == (HotkeyModifiers.Control | HotkeyModifiers.Alt), "F12 not reset");
        });

        Test("SnapOverlays defaults on, detaches network overlay when disabled, and persists across save/load", () =>
        {
            var path = Path.GetTempFileName();
            var originalSnap = AppSettings.Instance.SnapOverlays;
            var originalAttached = AppSettings.Instance.NetworkOverlay.AttachedToReconnect;
            var originalLeft = AppSettings.Instance.NetworkOverlay.Left;
            var originalTop = AppSettings.Instance.NetworkOverlay.Top;
            try
            {
                var defaults = new AppSettings();
                Check(defaults.SnapOverlays, "SnapOverlays should default to true");

                defaults.SnapOverlays = false;
                defaults.NetworkOverlay.AttachedToReconnect = true;
                defaults.NetworkOverlay.Left = double.NaN;
                defaults.NetworkOverlay.Top = double.NaN;
                defaults.Normalize();
                Check(!defaults.NetworkOverlay.AttachedToReconnect, "Normalize must clear AttachedToReconnect when SnapOverlays is false");

                File.WriteAllText(path, "<AppSettings><OverlayScalePercent>110</OverlayScalePercent></AppSettings>");
                AppSettings.Load(path);
                Check(AppSettings.Instance.SnapOverlays, "legacy settings without SnapOverlays should default to true");

                AppSettings.Instance.SnapOverlays = false;
                AppSettings.Instance.NetworkOverlay.Left = 320;
                AppSettings.Instance.NetworkOverlay.Top = 240;
                AppSettings.Instance.NetworkOverlay.AttachedToReconnect = true;
                AppSettings.Save(path);

                AppSettings.Instance.SnapOverlays = true;
                AppSettings.Load(path);
                Check(!AppSettings.Instance.SnapOverlays, "SnapOverlays=false did not persist");
                Check(!AppSettings.Instance.NetworkOverlay.AttachedToReconnect, "AttachedToReconnect stayed true after loading SnapOverlays=false");
                Check(AppSettings.Instance.NetworkOverlay.Left == 320 && AppSettings.Instance.NetworkOverlay.Top == 240,
                    "detached network overlay coordinates were lost");
            }
            finally
            {
                AppSettings.Instance.SnapOverlays = originalSnap;
                AppSettings.Instance.NetworkOverlay.AttachedToReconnect = originalAttached;
                AppSettings.Instance.NetworkOverlay.Left = originalLeft;
                AppSettings.Instance.NetworkOverlay.Top = originalTop;
                File.Delete(path);
            }
        });

        Test("HearthstoneLocator finds newest session log", () =>
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), "hs-loc-" + Guid.NewGuid().ToString("N"));
            try
            {
                var d1 = Directory.CreateDirectory(Path.Combine(tempRoot, "Logs", "Hearthstone_1"));
                File.WriteAllText(Path.Combine(d1.FullName, "Hearthstone.log"), "old");
                Thread.Sleep(30);
                var d2 = Directory.CreateDirectory(Path.Combine(tempRoot, "Logs", "Hearthstone_2"));
                var expected = Path.Combine(d2.FullName, "Hearthstone.log");
                File.WriteAllText(expected, "new");

                var found = HearthstoneLocator.FindLatestLogFile(tempRoot);
                Check(string.Equals(found, expected, StringComparison.OrdinalIgnoreCase), "did not pick newest log");

                Thread.Sleep(30);
                Directory.CreateDirectory(Path.Combine(tempRoot, "Logs", "Hearthstone_3_empty"));
                var foundAfterEmpty = HearthstoneLocator.FindLatestLogFile(tempRoot);
                Check(string.Equals(foundAfterEmpty, expected, StringComparison.OrdinalIgnoreCase), "empty newer dir broke log lookup");
                var gameStarted = File.GetLastWriteTimeUtc(expected).AddSeconds(1);
                Check(HearthstoneLocator.FindLatestLogFile(tempRoot, gameStarted) == null, "old session log was accepted");
                File.SetLastWriteTimeUtc(expected, gameStarted);
                Check(HearthstoneLocator.FindLatestLogFile(tempRoot, gameStarted) == expected, "current session log was rejected");

                var unreadable = Directory.CreateDirectory(Path.Combine(tempRoot, "Logs", "Hearthstone_4_unreadable"));
                var deniedAcl = unreadable.GetAccessControl();
                FileSystemAccessRule denyList;
                using (var identity = WindowsIdentity.GetCurrent())
                    denyList = new FileSystemAccessRule(identity.User, FileSystemRights.ListDirectory, AccessControlType.Deny);
                deniedAcl.AddAccessRule(denyList);
                unreadable.SetAccessControl(deniedAcl);
                try
                {
                    var accessDenied = false;
                    try { unreadable.GetFiles("Hearthstone.log"); }
                    catch (UnauthorizedAccessException) { accessDenied = true; }
                    Check(accessDenied, "test directory not actually blocked");
                    Check(HearthstoneLocator.FindLatestLogFile(tempRoot) == expected, "unreadable session masked valid log");
                }
                finally
                {
                    deniedAcl.RemoveAccessRuleSpecific(denyList);
                    unreadable.SetAccessControl(deniedAcl);
                }
            }
            finally
            {
                if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
            }
        });

        Test("settings round trip preserves malformed XML before replacing it", () =>
        {
            var path = Path.GetTempFileName();
            var originalMini = AppSettings.Instance.UseMiniOverlay;
            const string invalid = "<AppSettings><UseMiniOverlay>";
            try
            {
                File.WriteAllText(path, invalid);
                AppSettings.Load(path);
                AppSettings.Instance.UseMiniOverlay = true;
                AppSettings.Save(path);
                var backups = Directory.GetFiles(Path.GetDirectoryName(path), Path.GetFileName(path) + ".*.corrupt");
                Check(backups.Length == 1 && File.ReadAllText(backups[0]) == invalid, "invalid XML was not preserved");
                AppSettings.Instance.UseMiniOverlay = false;
                AppSettings.Load(path);
                Check(AppSettings.Instance.UseMiniOverlay, "saved overlay setting was not restored");
            }
            finally
            {
                AppSettings.Instance.UseMiniOverlay = originalMini;
                foreach (var backup in Directory.GetFiles(Path.GetDirectoryName(path), Path.GetFileName(path) + ".*.corrupt"))
                    File.Delete(backup);
                File.Delete(path);
            }
        });

        Test("settings preserve the original after a temporary sharing violation", () =>
        {
            var path = Path.GetTempFileName();
            const string original = "<AppSettings><OverlayScalePercent>125</OverlayScalePercent></AppSettings>";
            try
            {
                File.WriteAllText(path, original);
                using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
                    AppSettings.Load(path);
                AppSettings.Save(path);
                var backup = Directory.GetFiles(Path.GetDirectoryName(path), Path.GetFileName(path) + ".*.unreadable");
                Check(backup.Length == 1 && File.ReadAllText(backup[0]) == original, "unreadable settings were lost");
            }
            finally
            {
                foreach (var backup in Directory.GetFiles(Path.GetDirectoryName(path), Path.GetFileName(path) + ".*.unreadable"))
                    File.Delete(backup);
                File.Delete(path);
            }
        });

        Test("network overlay defaults off and detects the latest known region from the log", () =>
        {
            var path = Path.GetTempFileName();
            try
            {
                Check(!new AppSettings().NetworkOverlay.Enabled, "network overlay enabled by default");
                File.WriteAllText(path, "Connecting to server. address=us.actual.battle.net port=1119\n"
                    + "Connecting to server. address=kr.actual.battle.net port=1119\n"
                    + "Connecting to server. address=eu.actual.battle.net.example.org port=1119\n");
                Check(NetworkProbe.ReadRegion(path) == "ASIA", "incorrect region or address suffix not rejected");
                foreach (var sample in new[] { ("EU", "EU"), ("US", "US"), ("KR", "ASIA"),
                    ("TW", "ASIA"), ("ASIA", "ASIA"), ("CN", "CHINA"), ("CHINA", "CHINA") })
                {
                    File.WriteAllText(path, "Region: " + sample.Item1 + "\n");
                    Check(NetworkProbe.ReadRegion(path) == sample.Item2, "unexpected region for " + sample.Item1);
                }
                File.WriteAllText(path, "Network.GotoGameServe() address=192.0.2.1:1119\n");
                Check(NetworkProbe.ReadRegion(path) == null, "guessed a region from an IP");
            }
            finally { File.Delete(path); }
        });

        Test("TCP probe measures a successful loopback connection", () =>
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;
                Check(NetworkProbe.MeasureAsync(IPAddress.Loopback, port).GetAwaiter().GetResult().HasValue,
                    "loopback connection was not measured");
            }
            finally { listener.Stop(); }
        });

        Test("reconnect selects only an established matching TCP row", () =>
        {
            var address = IPAddress.Parse("192.0.2.1");
            const ushort port = 3724;
            using (var process = Process.GetCurrentProcess())
            {
                var row = new Iphlpapi.MIB_TCPROW_OWNER_PID
                {
                    owningPid = (uint)process.Id,
                    state = (uint)Iphlpapi.MIB_TCP_STATE.MIB_TCP_STATE_ESTAB,
                    remoteAddr = BitConverter.ToUInt32(address.GetAddressBytes(), 0),
                    remotePort = new byte[] { 0x0e, 0x8c, 0, 0 }
                };
                var otherPid = row;
                otherPid.owningPid = 0;
                var otherPort = row;
                otherPort.remotePort = new byte[] { 0x8c, 0x0e, 0, 0 };
                var otherState = row;
                otherState.state = (uint)Iphlpapi.MIB_TCP_STATE.MIB_TCP_STATE_LISTEN;
                var otherAddress = row;
                otherAddress.remoteAddr = BitConverter.ToUInt32(IPAddress.Parse("192.0.2.2").GetAddressBytes(), 0);
                var rows = new List<Iphlpapi.MIB_TCPROW_OWNER_PID> { otherPid, otherPort, otherState, otherAddress, row };
                var select = typeof(Reconnector).GetMethod("FindMatchingTcpConnections", BindingFlags.NonPublic | BindingFlags.Static);
                var args = new object[] { rows, new[] { process }, address, port, null };
                Check((int)select.Invoke(null, args) == 1 && ((Iphlpapi.MIB_TCPROW_OWNER_PID)args[4]).RemotePort == port,
                    "incorrect TCP row selection or remote port byte order");
            }
        });

        Test("reconnect timeout and match end restore the controller state", () =>
        {
            const BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance;
            var dispatcher = Dispatcher.CurrentDispatcher;
            using (var controller = new ReconnectController(dispatcher))
            {
                var type = typeof(ReconnectController);
                var reconnector = (Reconnector)type.GetField("reconnector", PrivateInstance).GetValue(controller);
                var pending = type.GetField("cooldownPendingAfterReconnect", PrivateInstance);
                reconnector.Status = ConnectionStatus.Disconnected;
                pending.SetValue(controller, true);
                Check(controller.GetSnapshot().VisualState == ReconnectVisualState.Disconnected, "missing disconnected state");
                type.GetMethod("DisconnectTimer_Tick", PrivateInstance).Invoke(controller, new object[] { null, EventArgs.Empty });
                Check(controller.GetSnapshot().VisualState == ReconnectVisualState.Cooldown, "timeout did not enter cooldown");

                reconnector.Status = ConnectionStatus.Disconnected;
                pending.SetValue(controller, true);
                controller.ClearRemoteEndpointForMatchEnd("synthetic match end");
                var frame = new DispatcherFrame();
                dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
                Check(reconnector.Status == ConnectionStatus.Connected
                    && controller.GetSnapshot().VisualState == ReconnectVisualState.Waiting, "match end did not clear cooldown");
            }
        });

        Test("controller resets cooldown on stop and isolates stale log watcher startup", () =>
        {
            const BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance;
            var dispatcher = Dispatcher.CurrentDispatcher;
            using (var controller = new ReconnectController(dispatcher))
            {
                var type = typeof(ReconnectController);
                var reconnector = (Reconnector)type.GetField("reconnector", PrivateInstance).GetValue(controller);
                var pending = type.GetField("cooldownPendingAfterReconnect", PrivateInstance);
                var attemptField = type.GetField("reconnectAttemptId", PrivateInstance);
                var remoteAddrField = type.GetField("reconnectRemoteAddr", PrivateInstance);
                var watcherField = type.GetField("logWatcher", PrivateInstance);
                var startingField = type.GetField("logWatcherStartInProgress", PrivateInstance);

                reconnector.Status = ConnectionStatus.Disconnected;
                pending.SetValue(controller, true);
                remoteAddrField.SetValue(controller, "203.0.113.10");
                type.GetMethod("DisconnectTimer_Tick", PrivateInstance).Invoke(controller, new object[] { null, EventArgs.Empty });
                Check(controller.GetSnapshot().VisualState == ReconnectVisualState.Cooldown, "expected cooldown before stop reset");

                var attemptBefore = (long)attemptField.GetValue(controller);
                type.GetMethod("ResetDisconnectAndCooldownState", PrivateInstance).Invoke(controller, null);
                Check(controller.GetSnapshot().VisualState == ReconnectVisualState.Waiting, "cooldown was not cleared on game stop");
                Check((long)attemptField.GetValue(controller) > attemptBefore, "reconnectAttemptId was not incremented");
                Check(remoteAddrField.GetValue(controller) == null, "reconnectRemoteAddr was not cleared");

                var activeWatcher = new LogWatcher(controller, Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".log"));
                var staleWatcher = new LogWatcher(controller, Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".log"));
                try
                {
                    watcherField.SetValue(controller, activeWatcher);
                    startingField.SetValue(controller, true);
                    var startMethod = type.GetMethod("StartLogWatcherAsync", PrivateInstance);
                    var staleTask = (System.Threading.Tasks.Task)startMethod.Invoke(controller, new object[] { staleWatcher });
                    staleTask.GetAwaiter().GetResult();
                    Check((bool)startingField.GetValue(controller), "stale watcher cleared logWatcherStartInProgress for newer watcher");
                    Check(ReferenceEquals(watcherField.GetValue(controller), activeWatcher), "stale watcher replaced active watcher");
                }
                finally
                {
                    watcherField.SetValue(controller, null);
                    activeWatcher.Dispose();
                    staleWatcher.Dispose();
                }
            }
        });

        Test("NetworkProbe ignores invalid paths and HearthstoneLocator accepts freshly created logs", () =>
        {
            Check(NetworkProbe.ReadRegion("bad|path<>Hearthstone.log") == null, "invalid path should return null");

            var tempRoot = Path.Combine(Path.GetTempPath(), "hs-loc-ctime-" + Guid.NewGuid().ToString("N"));
            try
            {
                var sessionDir = Directory.CreateDirectory(Path.Combine(tempRoot, "Logs", "Hearthstone_fresh"));
                var logPath = Path.Combine(sessionDir.FullName, "Hearthstone.log");
                File.WriteAllText(logPath, "fresh");
                var now = DateTime.UtcNow;
                File.SetCreationTimeUtc(logPath, now.AddSeconds(2));
                File.SetLastWriteTimeUtc(logPath, now.AddSeconds(-2));
                Check(string.Equals(HearthstoneLocator.FindLatestLogFile(tempRoot, now), logPath, StringComparison.OrdinalIgnoreCase),
                    "freshly created log with lagged LastWriteTimeUtc was rejected");
            }
            finally
            {
                if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
            }
        });

        Test("watcher finds active match endpoint more than 16 MiB before EOF in background", () =>
        {
            var path = Path.GetTempFileName();
            try
            {
                var endpointLine = Encoding.UTF8.GetBytes("Network.GotoGameServe() address=203.0.113.55:1119\n");
                var fillerLine = Encoding.UTF8.GetBytes(new string('A', 1023) + "\n");
                using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read))
                {
                    fs.Write(endpointLine, 0, endpointLine.Length);
                    for (var i = 0; i < 17 * 1024; i++) // 17 MiB > MaxInitialEndpointScanBytes (16 MiB)
                        fs.Write(fillerLine, 0, fillerLine.Length);
                }

                var sink = new FakeSink();
                using (var watcher = new LogWatcher(sink, path))
                {
                    Check(watcher.StartAsync().GetAwaiter().GetResult(), "watcher failed to start on >16 MiB log");
                    Check(SpinWait.SpinUntil(() => sink.Address == "203.0.113.55" && sink.Port == 1119, 5000),
                        "background historical scan did not recover endpoint beyond 16 MiB");
                }

                // Also verify a line straddling the exact 16 MiB scan boundary is not missed
                var boundarySize = 16 * 1024 * 1024;
                var straddlePrefix = Encoding.UTF8.GetBytes("I 00:00:01.0000000 start\n");
                using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read))
                {
                    fs.Write(straddlePrefix, 0, straddlePrefix.Length);
                    fs.Write(endpointLine, 0, endpointLine.Length);
                    // Make total length = straddlePrefix + endpointLine/2 + 16 MiB so lowerBound lands inside endpointLine
                    var targetTail = boundarySize - (endpointLine.Length / 2);
                    var written = 0;
                    while (written < targetTail)
                    {
                        var chunk = Math.Min(fillerLine.Length, targetTail - written);
                        if (chunk < fillerLine.Length)
                        {
                            var lastLine = Encoding.UTF8.GetBytes(new string('B', Math.Max(0, chunk - 1)) + "\n");
                            fs.Write(lastLine, 0, lastLine.Length);
                            written += lastLine.Length;
                        }
                        else
                        {
                            fs.Write(fillerLine, 0, fillerLine.Length);
                            written += fillerLine.Length;
                        }
                    }
                }

                var boundarySink = new FakeSink();
                using (var watcher = new LogWatcher(boundarySink, path))
                {
                    Check(watcher.StartAsync().GetAwaiter().GetResult(), "watcher failed on boundary log");
                    Check(SpinWait.SpinUntil(() => boundarySink.Address == "203.0.113.55" && boundarySink.Port == 1119, 5000),
                        "endpoint straddling the 16 MiB chunk boundary was missed");
                }
            }
            finally { File.Delete(path); }
        });

        Test("non-EndGameScreen disconnect does not evict active endpoint fingerprint on growing overwrite", () =>
        {
            var path = Path.GetTempFileName();
            try
            {
                var head = new string('H', 600) + "\n";
                var tail = new string('T', 600) + "\n";
                var lineA = "Network.GotoGameServe() address=203.0.113.10:1119\n";
                var lineB = "Network.GotoGameServe() address=203.0.113.20:3724\n";
                var reconnectDisconnect = "Network.DisconnectFromGameServer() - Reason: Reconnect\n";
                Check(lineA.Length == lineB.Length, "test endpoint lines must have equal length");

                File.WriteAllText(path, head + lineA + reconnectDisconnect + tail, new UTF8Encoding(false));
                var sink = new FakeSink();
                var handler = new ConnectionLogHandler();
                using (var reader = new LogReader(path))
                {
                    var resetCount = 0;
                    reader.OnReset += () =>
                    {
                        resetCount++;
                        sink.ClearRemoteEndpointForMatchEnd("log reset");
                    };
                    reader.LineHandler = line => handler.Handle(line, sink);

                    var readMethod = typeof(LogReader).GetMethod("ReadAvailableLines", BindingFlags.NonPublic | BindingFlags.Instance);
                    readMethod.Invoke(reader, null);
                    Check(sink.Address == "203.0.113.10" && sink.Port == 1119, "initial endpoint A not read");

                    // Overwrite address A with address B in-place while preserving head, reconnectDisconnect, tail, and growing the file
                    File.WriteAllText(path, head + lineB + reconnectDisconnect + tail + "normal_trailing_line\n", new UTF8Encoding(false));
                    readMethod.Invoke(reader, null);
                    Check(resetCount == 1, "growing overwrite of active endpoint after non-EndGameScreen disconnect did not trigger reset");
                    Check(sink.Address == "203.0.113.20" && sink.Port == 3724, "new endpoint B was not picked up after reset");
                }
            }
            finally { File.Delete(path); }
        });

        Test("NetworkProbe detects region after 256 KiB and scanner continues incrementally across split lines, truncation, and in-place overwrites", () =>
        {
            var path = Path.GetTempFileName();
            try
            {
                var filler = new string('x', 1023) + "\n";
                var sb = new StringBuilder();
                for (var i = 0; i < 300; i++) // 300 KiB > 256 KiB
                    sb.Append(filler);
                File.WriteAllText(path, sb.ToString() + "Region: EU\n", new UTF8Encoding(false));
                Check(NetworkProbe.ReadRegion(path) == "EU", "ReadRegion missed Region: EU after 256 KiB");

                // Incremental RegionLogScanner across split line, login-to-client upgrade, and truncation
                var scanner = new NetworkProbe.RegionLogScanner();
                File.WriteAllText(path, sb.ToString() + "Connecting to server. address=us.actual.battle.net port=1119\nRegi", new UTF8Encoding(false));
                Check(scanner.Scan(path) == "US", "initial login region not detected");
                File.AppendAllText(path, "on: KR\n", new UTF8Encoding(false));
                Check(scanner.Scan(path) == "ASIA", "scanner did not upgrade login region after split client region line");

                // Truncate file with a different region -> scanner must reset and read from start
                File.WriteAllText(path, "Region: EU\n", new UTF8Encoding(false));
                Check(scanner.Scan(path) == "EU", "scanner did not reset after truncation");

                // Same-length overwrite replacing non-region text with Region: KR
                var blankLine = "xxxxxxxxxx\n";
                var krLine = "Region: KR\n";
                Check(blankLine.Length == krLine.Length, "test region lines must match length");
                var overwriteScanner = new NetworkProbe.RegionLogScanner();
                File.WriteAllText(path, blankLine, new UTF8Encoding(false));
                Check(overwriteScanner.Scan(path) == null, "unexpected region before overwrite");
                File.WriteAllText(path, krLine, new UTF8Encoding(false));
                Check(overwriteScanner.Scan(path) == "ASIA", "scanner missed same-length head overwrite");

                // Same-length middle overwrite preserving >512B head and >256B tail
                var head = new string('H', 600) + "\n";
                var tail = new string('T', 600) + "\n";
                File.WriteAllText(path, head + blankLine + tail, new UTF8Encoding(false));
                Check(overwriteScanner.Scan(path) == null, "stale region survived reset");
                File.WriteAllText(path, head + krLine + tail, new UTF8Encoding(false));
                Check(overwriteScanner.Scan(path) == "ASIA", "scanner missed same-length middle overwrite");

                // Overwrite removing region must clear cached region
                File.WriteAllText(path, head + blankLine + tail, new UTF8Encoding(false));
                Check(overwriteScanner.Scan(path) == null, "stale region survived region removal overwrite");
            }
            finally { File.Delete(path); }
        });

        Test("custom Hearthstone directory strips paired quotes and rejects invalid paths without crashing", () =>
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), "hs-quoted-" + Guid.NewGuid().ToString("N"));
            var settingsPath = Path.GetTempFileName();
            var originalCustomDir = AppSettings.Instance.CustomHearthstoneDirectory;
            try
            {
                Directory.CreateDirectory(Path.Combine(tempRoot, "Logs"));
                var quoted = "\"" + tempRoot + "\"";

                Check(HearthstoneLocator.TryNormalizeCustomDirectory(quoted, out var normalized)
                    && string.Equals(normalized, tempRoot, StringComparison.Ordinal),
                    "paired quotes were not stripped");
                Check(string.Equals(HearthstoneLocator.FindHearthstoneDirectory(quoted), tempRoot, StringComparison.OrdinalIgnoreCase),
                    "FindHearthstoneDirectory failed on quoted path");

                foreach (var invalid in new[] { "\"" + tempRoot, tempRoot + "|bad", tempRoot + "<bad>", "C::\\BadPath", tempRoot + "\\*" })
                {
                    Check(!HearthstoneLocator.TryNormalizeCustomDirectory(invalid, out _), "invalid path was accepted: " + invalid);
                    HearthstoneLocator.FindHearthstoneDirectory(invalid);
                    Check(HearthstoneLocator.FindLatestLogFile(invalid) == null, "FindLatestLogFile accepted invalid path: " + invalid);
                }

                // Already-saved quoted path loads cleanly and unquotes
                File.WriteAllText(settingsPath, "<AppSettings><CustomHearthstoneDirectory>&quot;" + tempRoot + "&quot;</CustomHearthstoneDirectory></AppSettings>");
                AppSettings.Load(settingsPath);
                Check(string.Equals(AppSettings.Instance.CustomHearthstoneDirectory, tempRoot, StringComparison.Ordinal),
                    "saved quoted directory was not normalized on load");

                // Already-saved invalid path clears safely and does not break controller startup/apply
                File.WriteAllText(settingsPath, "<AppSettings><CustomHearthstoneDirectory>bad|path&quot;</CustomHearthstoneDirectory></AppSettings>");
                AppSettings.Load(settingsPath);
                Check(AppSettings.Instance.CustomHearthstoneDirectory == string.Empty, "saved invalid directory was not cleared on load");
                using (var controller = new ReconnectController(Dispatcher.CurrentDispatcher))
                {
                    controller.ApplySettings();
                }
            }
            finally
            {
                AppSettings.Instance.CustomHearthstoneDirectory = originalCustomDir;
                if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
                File.Delete(settingsPath);
            }
        });

        Test("LogReader rolls back partial line state on handler exception and AppSettings.Save supports relative filename", () =>
        {
            var path = Path.GetTempFileName();
            var tempDir = Path.Combine(Path.GetTempPath(), "hs-rel-" + Guid.NewGuid().ToString("N"));
            var origDir = Environment.CurrentDirectory;
            try
            {
                File.WriteAllText(path, "Network.GotoGameServe() address=203.0.113.", new UTF8Encoding(false));
                using (var reader = new LogReader(path))
                {
                    var lines = new List<string>();
                    var failSecond = true;
                    reader.LineHandler = line =>
                    {
                        if (failSecond && line.Contains("203.0.113.88"))
                        {
                            failSecond = false;
                            throw new InvalidOperationException("transient handler error");
                        }
                        lines.Add(line);
                        return true;
                    };
                    var readMethod = typeof(LogReader).GetMethod("ReadAvailableLines", BindingFlags.NonPublic | BindingFlags.Instance);
                    readMethod.Invoke(reader, null);

                    File.AppendAllText(path, "11:1119\nNetwork.GotoGameServe() address=203.0.113.88:3724\n", new UTF8Encoding(false));
                    var threw = false;
                    try { readMethod.Invoke(reader, null); }
                    catch (TargetInvocationException) { threw = true; }
                    Check(threw, "expected exception on second line");

                    lines.Clear();
                    readMethod.Invoke(reader, null);
                    Check(lines.Count == 2
                        && lines[0] == "Network.GotoGameServe() address=203.0.113.11:1119"
                        && lines[1] == "Network.GotoGameServe() address=203.0.113.88:3724",
                        "partial line state was corrupted after handler exception");
                }

                Directory.CreateDirectory(tempDir);
                Environment.CurrentDirectory = tempDir;
                AppSettings.Save("relative_settings.xml");
                Check(File.Exists(Path.Combine(tempDir, "relative_settings.xml")), "relative settings filename failed to save");
            }
            finally
            {
                Environment.CurrentDirectory = origDir;
                if (File.Exists(path)) File.Delete(path);
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        });

        Test("HotkeyManager rejects unmapped keys and Localization EN/RU dictionaries match keys and placeholders", () =>
        {
            using (var manager = new HotkeyManager())
            {
                Check(!manager.Register(Key.DeadCharProcessed, HotkeyModifiers.Control), "unmapped dead key should be rejected");
            }

            var locType = typeof(Localization);
            var en = (Dictionary<string, string>)locType.GetField("En", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
            var ru = (Dictionary<string, string>)locType.GetField("Ru", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
            Check(en.Count > 0 && en.Count == ru.Count, "EN/RU key count mismatch: " + en.Count + " vs " + ru.Count);

            var placeholderRx = new System.Text.RegularExpressions.Regex(@"\{\d+\}");
            foreach (var kv in en)
            {
                Check(ru.TryGetValue(kv.Key, out var ruVal), "missing RU localization key: " + kv.Key);
                var enPlaceholders = new HashSet<string>();
                foreach (System.Text.RegularExpressions.Match m in placeholderRx.Matches(kv.Value))
                    enPlaceholders.Add(m.Value);
                var ruPlaceholders = new HashSet<string>();
                foreach (System.Text.RegularExpressions.Match m in placeholderRx.Matches(ruVal))
                    ruPlaceholders.Add(m.Value);
                Check(enPlaceholders.SetEquals(ruPlaceholders), "placeholder mismatch for key: " + kv.Key);
            }
        });

        Console.WriteLine("Failures: " + failures);
        return failures == 0 ? 0 : 1;
    }

    static void CheckUnsupportedEndpoint(string endpoint)
    {
        using (var controller = new ReconnectController(Dispatcher.CurrentDispatcher))
        {
            var handler = new ConnectionLogHandler();
            handler.Handle("Network.GotoGameServe() address=203.0.113.10:1119", controller);
            Check(controller.GetSnapshot().RemoteAddress == "203.0.113.10", "initial IPv4 not set");
            handler.Handle("Network.GotoGameServe() address=" + endpoint, controller);
            var snapshot = controller.GetSnapshot();
            Check(snapshot.RemoteAddress == null && snapshot.RemotePort == 0 && snapshot.EndpointUnsupported,
                "invalid endpoint did not clear the cached IPv4");
        }
    }
}
