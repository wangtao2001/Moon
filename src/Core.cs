using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace Moon
{
    public static class AppPaths
    {
        public const string AppName = "Moon";

        public static string ConfigDirectory
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    AppName);
            }
        }

        public static string ConfigFile
        {
            get { return Path.Combine(ConfigDirectory, "config.ini"); }
        }

        public static string LogDirectory
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    AppName);
            }
        }

        public static string LogFile
        {
            get { return Path.Combine(LogDirectory, "relay.log"); }
        }
    }

    public sealed class RelayConfig
    {
        public const int DefaultFixedPort = 22222;
        public const int DefaultWarmIntervalSeconds = 210;

        public int FixedPort { get; set; }
        public bool ManualMode { get; set; }
        public int LockedPort { get; set; }
        public bool KeepWarm { get; set; }
        public int WarmIntervalSeconds { get; set; }

        public RelayConfig()
        {
            FixedPort = DefaultFixedPort;
            ManualMode = false;
            LockedPort = 0;
            KeepWarm = false;
            WarmIntervalSeconds = DefaultWarmIntervalSeconds;
        }

        public static bool IsValidPort(int port)
        {
            return port >= 1024 && port <= 65535;
        }

        public static RelayConfig Load(string path)
        {
            RelayConfig config = new RelayConfig();
            try
            {
                if (!File.Exists(path))
                {
                    return config;
                }

                bool manual = false;
                string[] lines = File.ReadAllLines(path);
                foreach (string rawLine in lines)
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";") || line.StartsWith("["))
                    {
                        continue;
                    }

                    int equals = line.IndexOf('=');
                    if (equals <= 0)
                    {
                        continue;
                    }

                    string key = line.Substring(0, equals).Trim().ToLowerInvariant();
                    string value = line.Substring(equals + 1).Trim();
                    if (key == "fixedport")
                    {
                        int parsed;
                        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out parsed) &&
                            IsValidPort(parsed))
                        {
                            config.FixedPort = parsed;
                        }
                    }
                    else if (key == "mode")
                    {
                        manual = string.Equals(value, "manual", StringComparison.OrdinalIgnoreCase);
                    }
                    else if (key == "lockedport")
                    {
                        int parsed;
                        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out parsed) &&
                            parsed > 0 && parsed <= 65535)
                        {
                            config.LockedPort = parsed;
                        }
                    }
                    else if (key == "keepwarm")
                    {
                        config.KeepWarm =
                            string.Equals(value, "1", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(value, "on", StringComparison.OrdinalIgnoreCase);
                    }
                    else if (key == "warmintervalseconds")
                    {
                        int parsed;
                        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out parsed) &&
                            parsed >= 60 && parsed <= 270)
                        {
                            config.WarmIntervalSeconds = parsed;
                        }
                    }
                }

                config.ManualMode = manual && config.LockedPort > 0;
                if (!config.ManualMode)
                {
                    config.LockedPort = 0;
                }
            }
            catch
            {
                // Invalid or unreadable configuration falls back to safe defaults.
                config = new RelayConfig();
            }

            return config;
        }

        public void Save(string path)
        {
            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string[] lines = new string[]
            {
                "# Moon configuration",
                "[relay]",
                "FixedPort=" + FixedPort.ToString(CultureInfo.InvariantCulture),
                "Mode=" + (ManualMode ? "manual" : "auto"),
                "LockedPort=" + (ManualMode ? LockedPort : 0).ToString(CultureInfo.InvariantCulture),
                "KeepWarm=" + (KeepWarm ? "1" : "0"),
                "WarmIntervalSeconds=" + WarmIntervalSeconds.ToString(CultureInfo.InvariantCulture)
            };
            File.WriteAllLines(path, lines, new UTF8Encoding(false));
        }
    }

    public sealed class FileLog : IDisposable
    {
        private readonly object _gate = new object();
        private readonly string _path;
        private readonly long _maxBytes;

        public string DirectoryPath { get; private set; }

        public FileLog(string path, long maxBytes)
        {
            _path = path;
            _maxBytes = maxBytes > 1024 ? maxBytes : 2L * 1024L * 1024L;
            DirectoryPath = Path.GetDirectoryName(path);
            try
            {
                if (!string.IsNullOrEmpty(DirectoryPath))
                {
                    Directory.CreateDirectory(DirectoryPath);
                }
            }
            catch
            {
                // Logging must never prevent the relay from running.
            }
        }

        public void Info(string message)
        {
            Write("INFO", message);
        }

        public void Warn(string message)
        {
            Write("WARN", message);
        }

        public void Error(string message)
        {
            Write("ERROR", message);
        }

        private void Write(string level, string message)
        {
            lock (_gate)
            {
                try
                {
                    if (!string.IsNullOrEmpty(DirectoryPath))
                    {
                        Directory.CreateDirectory(DirectoryPath);
                    }

                    FileInfo info = new FileInfo(_path);
                    if (info.Exists && info.Length >= _maxBytes)
                    {
                        string oldPath = _path + ".old";
                        if (File.Exists(oldPath))
                        {
                            File.Delete(oldPath);
                        }
                        File.Move(_path, oldPath);
                    }

                    string line = string.Format(
                        CultureInfo.InvariantCulture,
                        "{0:yyyy-MM-dd HH:mm:ss.fff} [{1}] {2}{3}",
                        DateTime.Now,
                        level,
                        message,
                        Environment.NewLine);
                    File.AppendAllText(_path, line, new UTF8Encoding(false));
                }
                catch
                {
                    // Logging failure is intentionally ignored.
                }
            }
        }

        public void Dispose()
        {
            // Nothing is held open between writes.
        }
    }

    public sealed class TunnelListenerInfo
    {
        public int Port { get; set; }
        public int Pid { get; set; }
        public string Address { get; set; }

        public TunnelListenerInfo()
        {
            Address = "127.0.0.1";
        }
    }

    public static class TunnelDiscovery
    {
        public const string TunnelProcessName = "bh_am_pfe_tunnel";

        private const int AfInet = 2;
        private const int AfInet6 = 23;
        private const int TcpTableOwnerPidListener = 3;
        private const int TcpTableOwnerPidAll = 5;
        private const int TcpStateEstablished = 5;
        private const uint ErrorInsufficientBuffer = 122;

        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern uint GetExtendedTcpTable(
            IntPtr pTcpTable,
            ref int pdwSize,
            bool bOrder,
            int ulAf,
            int tableClass,
            uint reserved);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryFullProcessImageNameW(
            IntPtr processHandle,
            uint flags,
            StringBuilder name,
            ref int size);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        public static List<TunnelListenerInfo> GetTunnelListeners()
        {
            Dictionary<int, TunnelListenerInfo> found = new Dictionary<int, TunnelListenerInfo>();
            Dictionary<int, bool> processNameCache = new Dictionary<int, bool>();
            ReadTable(AfInet, false, processNameCache, found);
            ReadTable(AfInet6, true, processNameCache, found);
            return found.Values.OrderBy(item => item.Port).ToList();
        }

        // Counts the tunnel process's accepted ESTABLISHED sockets per listen port.
        // This includes direct Xshell clients and connections relayed by Moon.
        public static Dictionary<int, int> GetActiveConnectionCounts(IList<TunnelListenerInfo> listeners)
        {
            Dictionary<int, int> counts = new Dictionary<int, int>();
            if (listeners == null || listeners.Count == 0)
            {
                return counts;
            }

            HashSet<int> tunnelPids = new HashSet<int>();
            HashSet<int> ports = new HashSet<int>();
            foreach (TunnelListenerInfo listener in listeners)
            {
                tunnelPids.Add(listener.Pid);
                ports.Add(listener.Port);
                counts[listener.Port] = 0;
            }

            CountEstablishedRows(AfInet, false, tunnelPids, ports, counts);
            CountEstablishedRows(AfInet6, true, tunnelPids, ports, counts);
            return counts;
        }

        private static void CountEstablishedRows(
            int addressFamily,
            bool ipv6,
            HashSet<int> tunnelPids,
            HashSet<int> ports,
            Dictionary<int, int> counts)
        {
            int bufferSize = 0;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                uint result = GetExtendedTcpTable(
                    IntPtr.Zero,
                    ref bufferSize,
                    false,
                    addressFamily,
                    TcpTableOwnerPidAll,
                    0);
                if (result != ErrorInsufficientBuffer && result != 0)
                {
                    throw new Win32Exception((int)result, "GetExtendedTcpTable failed while sizing connections.");
                }
                if (bufferSize <= 0)
                {
                    return;
                }

                IntPtr buffer = Marshal.AllocHGlobal(bufferSize);
                try
                {
                    result = GetExtendedTcpTable(
                        buffer,
                        ref bufferSize,
                        false,
                        addressFamily,
                        TcpTableOwnerPidAll,
                        0);
                    if (result == ErrorInsufficientBuffer)
                    {
                        continue;
                    }
                    if (result != 0)
                    {
                        throw new Win32Exception((int)result, "GetExtendedTcpTable failed while reading connections.");
                    }

                    int count = Marshal.ReadInt32(buffer, 0);
                    if (count < 0)
                    {
                        return;
                    }

                    int rowSize = ipv6 ? 56 : 24;
                    for (int i = 0; i < count; i++)
                    {
                        IntPtr row = IntPtr.Add(buffer, 4 + i * rowSize);
                        int state = Marshal.ReadInt32(row, ipv6 ? 48 : 0);
                        if (state != TcpStateEstablished)
                        {
                            continue;
                        }

                        int pid = Marshal.ReadInt32(row, ipv6 ? 52 : 20);
                        if (!tunnelPids.Contains(pid))
                        {
                            continue;
                        }

                        int rawPort = Marshal.ReadInt32(row, ipv6 ? 20 : 8);
                        int port = (int)(ushort)IPAddress.NetworkToHostOrder((short)(rawPort & 0xFFFF));
                        if (ports.Contains(port))
                        {
                            counts[port] = counts[port] + 1;
                        }
                    }
                    return;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }

            throw new Win32Exception((int)ErrorInsufficientBuffer, "The TCP connection table changed while it was being read.");
        }

        private static void ReadTable(
            int addressFamily,
            bool ipv6,
            Dictionary<int, bool> processNameCache,
            Dictionary<int, TunnelListenerInfo> found)
        {
            int bufferSize = 0;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                uint result = GetExtendedTcpTable(
                    IntPtr.Zero,
                    ref bufferSize,
                    false,
                    addressFamily,
                    TcpTableOwnerPidListener,
                    0);

                if (result != ErrorInsufficientBuffer && result != 0)
                {
                    throw new Win32Exception((int)result, "GetExtendedTcpTable failed while sizing the table.");
                }
                if (bufferSize <= 0)
                {
                    return;
                }

                IntPtr buffer = Marshal.AllocHGlobal(bufferSize);
                try
                {
                    result = GetExtendedTcpTable(
                        buffer,
                        ref bufferSize,
                        false,
                        addressFamily,
                        TcpTableOwnerPidListener,
                        0);
                    if (result == ErrorInsufficientBuffer)
                    {
                        continue;
                    }
                    if (result != 0)
                    {
                        throw new Win32Exception((int)result, "GetExtendedTcpTable failed while reading the table.");
                    }

                    int count = Marshal.ReadInt32(buffer, 0);
                    if (count < 0)
                    {
                        return;
                    }

                    int rowSize = ipv6 ? 56 : 24;
                    for (int i = 0; i < count; i++)
                    {
                        IntPtr row = IntPtr.Add(buffer, 4 + i * rowSize);
                        int pid;
                        int port;

                        if (ipv6)
                        {
                            byte[] addressBytes = new byte[16];
                            Marshal.Copy(row, addressBytes, 0, 16);
                            IPAddress address = new IPAddress(addressBytes);
                            if (!IPAddress.IsLoopback(address))
                            {
                                continue;
                            }

                            int scopeId = Marshal.ReadInt32(row, 16);
                            if (scopeId != 0)
                            {
                                continue;
                            }

                            int rawPort = Marshal.ReadInt32(row, 20);
                            port = (int)(ushort)IPAddress.NetworkToHostOrder((short)(rawPort & 0xFFFF));
                            pid = Marshal.ReadInt32(row, 52);
                        }
                        else
                        {
                            uint addressValue = (uint)Marshal.ReadInt32(row, 4);
                            byte[] addressBytes = BitConverter.GetBytes(addressValue);
                            if (addressBytes[0] != 127 || addressBytes[1] != 0 ||
                                addressBytes[2] != 0 || addressBytes[3] != 1)
                            {
                                continue;
                            }

                            int rawPort = Marshal.ReadInt32(row, 8);
                            port = (int)(ushort)IPAddress.NetworkToHostOrder((short)(rawPort & 0xFFFF));
                            pid = Marshal.ReadInt32(row, 20);
                        }

                        if (port <= 0 || found.ContainsKey(port) ||
                            !IsTunnelProcess(pid, processNameCache))
                        {
                            continue;
                        }

                        TunnelListenerInfo info = new TunnelListenerInfo();
                        info.Port = port;
                        info.Pid = pid;
                        found.Add(port, info);
                    }

                    return;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }

            throw new Win32Exception((int)ErrorInsufficientBuffer, "The TCP listener table changed while it was being read.");
        }

        private static bool IsTunnelProcess(int pid, Dictionary<int, bool> processNameCache)
        {
            bool isTunnel;
            if (processNameCache.TryGetValue(pid, out isTunnel))
            {
                return isTunnel;
            }

            isTunnel = false;
            IntPtr processHandle = OpenProcess(0x1000, false, pid);
            if (processHandle != IntPtr.Zero)
            {
                try
                {
                    StringBuilder imageName = new StringBuilder(1024);
                    int capacity = imageName.Capacity;
                    if (QueryFullProcessImageNameW(processHandle, 0, imageName, ref capacity))
                    {
                        string processName = Path.GetFileNameWithoutExtension(imageName.ToString());
                        isTunnel = string.Equals(
                            processName,
                            TunnelProcessName,
                            StringComparison.OrdinalIgnoreCase);
                    }
                }
                finally
                {
                    CloseHandle(processHandle);
                }
            }

            if (isTunnel)
            {
                processNameCache[pid] = true;
                return true;
            }

            try
            {
                using (Process process = Process.GetProcessById(pid))
                {
                    isTunnel = string.Equals(
                        process.ProcessName,
                        TunnelProcessName,
                        StringComparison.OrdinalIgnoreCase);
                }
            }
            catch
            {
                isTunnel = false;
            }

            processNameCache[pid] = isTunnel;
            return isTunnel;
        }
    }

    public static class XshellProfileHint
    {
        public static int? GetLatestLoopbackPort()
        {
            string sessionsDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "NetSarang",
                "Xshell",
                "Sessions");
            return GetLatestLoopbackPort(sessionsDirectory);
        }

        public static int? GetLatestLoopbackPort(string sessionsDirectory)
        {
            try
            {
                if (!Directory.Exists(sessionsDirectory))
                {
                    return null;
                }

                FileInfo[] files = new DirectoryInfo(sessionsDirectory).GetFiles("*.xsh");
                IOrderedEnumerable<FileInfo> ordered = files.OrderByDescending(file => file.LastWriteTimeUtc);
                foreach (FileInfo file in ordered)
                {
                    int? port = ReadLoopbackPort(file.FullName);
                    if (port.HasValue)
                    {
                        return port;
                    }
                }
            }
            catch
            {
                // The hint is optional and must never block relay startup.
            }

            return null;
        }

        public static int? ReadLoopbackPort(string profilePath)
        {
            try
            {
                using (FileStream stream = new FileStream(
                    profilePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete))
                using (StreamReader reader = new StreamReader(stream, Encoding.UTF8, true))
                {
                    bool inConnectionSection = false;
                    bool loopbackHost = false;
                    int port = 0;
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        string trimmed = line.Trim();
                        if (trimmed.StartsWith("[") && trimmed.EndsWith("]"))
                        {
                            inConnectionSection = string.Equals(
                                trimmed,
                                "[CONNECTION]",
                                StringComparison.OrdinalIgnoreCase);
                            continue;
                        }

                        if (!inConnectionSection)
                        {
                            continue;
                        }

                        if (trimmed.StartsWith("Host=", StringComparison.OrdinalIgnoreCase))
                        {
                            loopbackHost = string.Equals(
                                trimmed.Substring(5).Trim(),
                                "127.0.0.1",
                                StringComparison.OrdinalIgnoreCase);
                        }
                        else if (trimmed.StartsWith("Port=", StringComparison.OrdinalIgnoreCase))
                        {
                            int parsed;
                            if (int.TryParse(
                                trimmed.Substring(5).Trim(),
                                NumberStyles.None,
                                CultureInfo.InvariantCulture,
                                out parsed))
                            {
                                port = parsed;
                            }
                        }
                    }

                    if (loopbackHost && RelayConfig.IsValidPort(port))
                    {
                        return port;
                    }
                }
            }
            catch
            {
                // Ignore unreadable or malformed profile files.
            }

            return null;
        }
    }

    public sealed class TrackedTunnelPort
    {
        public int Port { get; set; }
        public int Pid { get; set; }
        public DateTime FirstSeenUtc { get; set; }
        public DateTime LastSeenUtc { get; set; }
        public long Sequence { get; set; }
    }

    public sealed class TrackerUpdate
    {
        public bool Initial { get; set; }
        public List<int> Added { get; private set; }
        public List<int> Removed { get; private set; }
        public List<TrackedTunnelPort> Active { get; set; }

        public TrackerUpdate()
        {
            Added = new List<int>();
            Removed = new List<int>();
            Active = new List<TrackedTunnelPort>();
        }
    }

    public sealed class TunnelPortTracker
    {
        private readonly Dictionary<int, TrackedTunnelPort> _active = new Dictionary<int, TrackedTunnelPort>();
        private long _nextSequence;
        private bool _initialized;

        public TrackerUpdate Update(IEnumerable<TunnelListenerInfo> snapshot, int? startupHintPort)
        {
            Dictionary<int, TunnelListenerInfo> incoming = new Dictionary<int, TunnelListenerInfo>();
            foreach (TunnelListenerInfo listener in snapshot)
            {
                incoming[listener.Port] = listener;
            }

            TrackerUpdate update = new TrackerUpdate();
            update.Initial = !_initialized;

            List<int> removed = _active.Keys.Where(port => !incoming.ContainsKey(port)).ToList();
            foreach (int port in removed)
            {
                _active.Remove(port);
                update.Removed.Add(port);
            }

            DateTime now = DateTime.UtcNow;
            foreach (TunnelListenerInfo listener in incoming.Values)
            {
                TrackedTunnelPort existing;
                if (_active.TryGetValue(listener.Port, out existing))
                {
                    existing.Pid = listener.Pid;
                    existing.LastSeenUtc = now;
                    continue;
                }

                TrackedTunnelPort added = new TrackedTunnelPort();
                added.Port = listener.Port;
                added.Pid = listener.Pid;
                added.FirstSeenUtc = now;
                added.LastSeenUtc = now;
                added.Sequence = _initialized ? ++_nextSequence : 0;
                _active.Add(added.Port, added);
                update.Added.Add(added.Port);
            }

            if (!_initialized)
            {
                foreach (TrackedTunnelPort port in _active.Values.OrderBy(item => item.Port))
                {
                    port.Sequence = ++_nextSequence;
                }

                TrackedTunnelPort hinted;
                if (startupHintPort.HasValue &&
                    _active.TryGetValue(startupHintPort.Value, out hinted))
                {
                    hinted.Sequence = ++_nextSequence;
                }
            }

            _initialized = true;
            update.Active = _active.Values.OrderBy(item => item.Port).ToList();
            return update;
        }

        public int? GetSelectedPort(bool manualMode, int lockedPort)
        {
            return GetSelectedPort(manualMode, lockedPort, null);
        }

        public int? GetSelectedPort(bool manualMode, int lockedPort, ICollection<int> excludedPorts)
        {
            return GetSelectedPort(manualMode, lockedPort, excludedPorts, null);
        }

        public int? GetSelectedPort(
            bool manualMode,
            int lockedPort,
            ICollection<int> excludedPorts,
            ICollection<int> preferredPorts)
        {
            if (manualMode)
            {
                return _active.ContainsKey(lockedPort) ? (int?)lockedPort : null;
            }

            TrackedTunnelPort newest = null;
            TrackedTunnelPort newestPreferred = null;
            foreach (TrackedTunnelPort candidate in _active.Values)
            {
                if (excludedPorts != null && excludedPorts.Contains(candidate.Port))
                {
                    continue;
                }
                if (newest == null || candidate.Sequence > newest.Sequence)
                {
                    newest = candidate;
                }
                if (preferredPorts != null && preferredPorts.Contains(candidate.Port) &&
                    (newestPreferred == null || candidate.Sequence > newestPreferred.Sequence))
                {
                    newestPreferred = candidate;
                }
            }
            if (newestPreferred != null)
            {
                return newestPreferred.Port;
            }
            return newest == null ? (int?)null : newest.Port;
        }
    }

    public enum BackendHealthStatus
    {
        Unknown,
        Probing,
        Healthy,
        Failed
    }

    public sealed class BackendHealthInfo
    {
        public BackendHealthStatus Status { get; set; }
        public string Detail { get; set; }
        public DateTime CheckedAtUtc { get; set; }
        public int ConsecutiveFailures { get; set; }

        public BackendHealthInfo()
        {
            Status = BackendHealthStatus.Unknown;
            Detail = string.Empty;
            CheckedAtUtc = DateTime.MinValue;
            ConsecutiveFailures = 0;
        }
    }

    public sealed class BackendProbeResult
    {
        public int Port { get; set; }
        public BackendHealthStatus Status { get; set; }
        public string Detail { get; set; }
        public DateTime CheckedAtUtc { get; set; }

        public BackendProbeResult()
        {
            Detail = string.Empty;
        }
    }

    public static class TunnelProbe
    {
        public static async Task<BackendProbeResult> ProbeAsync(int port, int timeoutMs)
        {
            BackendProbeResult result = new BackendProbeResult();
            result.Port = port;
            result.Status = BackendHealthStatus.Failed;
            result.CheckedAtUtc = DateTime.UtcNow;

            if (!RelayConfig.IsValidPort(port) || timeoutMs < 100)
            {
                result.Detail = "探测参数无效";
                return result;
            }

            TcpClient client = new TcpClient();
            try
            {
                client.NoDelay = true;
                Task connectTask = client.ConnectAsync(IPAddress.Loopback, port);
                Task connectTimeout = Task.Delay(timeoutMs);
                Task connected = await Task.WhenAny(connectTask, connectTimeout).ConfigureAwait(false);
                if (connected != connectTask)
                {
                    result.Detail = "连接超时";
                    return result;
                }
                await connectTask.ConfigureAwait(false);

                NetworkStream stream = client.GetStream();
                byte[] buffer = new byte[256];
                using (CancellationTokenSource timeout = new CancellationTokenSource(timeoutMs))
                {
                    Task<int> readTask = stream.ReadAsync(buffer, 0, buffer.Length, timeout.Token);
                    Task readTimeout = Task.Delay(timeoutMs);
                    Task finished = await Task.WhenAny(readTask, readTimeout).ConfigureAwait(false);
                    if (finished != readTask)
                    {
                        timeout.Cancel();
                        result.Detail = "已连接，但等待 SSH banner 超时";
                        return result;
                    }

                    int count = await readTask.ConfigureAwait(false);
                    if (count <= 0)
                    {
                        result.Detail = "连接已建立，但对端未返回 SSH banner";
                        return result;
                    }

                    string response = Encoding.ASCII.GetString(buffer, 0, count);
                    int lineEnd = response.IndexOfAny(new char[] { '\r', '\n' });
                    string banner = (lineEnd >= 0 ? response.Substring(0, lineEnd) : response).Trim();
                    if (banner.StartsWith("SSH-", StringComparison.Ordinal))
                    {
                        result.Status = BackendHealthStatus.Healthy;
                        result.Detail = banner.Length <= 120 ? banner : banner.Substring(0, 120);
                    }
                    else
                    {
                        result.Detail = "端口有响应，但未返回 SSH banner";
                    }
                }
            }
            catch (SocketException ex)
            {
                result.Detail = "连接失败：" + ex.SocketErrorCode.ToString();
            }
            catch (OperationCanceledException)
            {
                result.Detail = "等待 SSH banner 超时";
            }
            catch (Exception ex)
            {
                result.Detail = "探测失败：" + ex.GetType().Name;
            }
            finally
            {
                try
                {
                    client.Close();
                }
                catch
                {
                }
                result.CheckedAtUtc = DateTime.UtcNow;
            }
            return result;
        }
    }

    public sealed class ActiveRelayConnection
    {
        public int Id { get; set; }
        public int BackendPort { get; set; }
        public TcpClient Client { get; set; }
        public TcpClient Backend { get; set; }
        public long BytesClientToBackend;
        public long BytesBackendToClient;
    }

    public sealed class TunnelRelayServer : IDisposable
    {
        private readonly int _listenPort;
        private readonly Func<int> _backendSelector;
        private readonly FileLog _log;
        private readonly ConcurrentDictionary<int, ActiveRelayConnection> _connections;
        private TcpListener _listener;
        private CancellationTokenSource _cts;
        private Task _acceptLoop;
        private int _nextConnectionId;
        private int _activeCount;
        private int _totalConnections;
        private long _lastNoBackendLogTicks;
        private volatile bool _listening;
        private int _disposed;

        public int ListenPort { get { return _listenPort; } }

        public bool IsListening
        {
            get { return _listening; }
        }

        public int ActiveConnectionCount
        {
            get { return Volatile.Read(ref _activeCount); }
        }

        public int TotalConnections
        {
            get { return Volatile.Read(ref _totalConnections); }
        }

        public TunnelRelayServer(int listenPort, Func<int> backendSelector, FileLog log)
        {
            if (!RelayConfig.IsValidPort(listenPort))
            {
                throw new ArgumentOutOfRangeException("listenPort");
            }
            if (backendSelector == null)
            {
                throw new ArgumentNullException("backendSelector");
            }
            if (log == null)
            {
                throw new ArgumentNullException("log");
            }

            _listenPort = listenPort;
            _backendSelector = backendSelector;
            _log = log;
            _connections = new ConcurrentDictionary<int, ActiveRelayConnection>();
        }

        public void Start()
        {
            if (_disposed != 0)
            {
                throw new ObjectDisposedException("TunnelRelayServer");
            }
            if (_listener != null)
            {
                throw new InvalidOperationException("Relay server has already been started.");
            }

            TcpListener listener = new TcpListener(IPAddress.Loopback, _listenPort);
            listener.Server.ExclusiveAddressUse = true;
            try
            {
                listener.Start(64);
            }
            catch
            {
                try
                {
                    listener.Stop();
                }
                catch
                {
                }
                throw;
            }

            _listener = listener;
            _cts = new CancellationTokenSource();
            _listening = true;
            _acceptLoop = Task.Run(() => AcceptLoopAsync(listener, _cts.Token));
            _log.Info(string.Format(
                CultureInfo.InvariantCulture,
                "固定入口开始监听 127.0.0.1:{0}，仅绑定回环地址。",
                _listenPort));
        }

        private async Task AcceptLoopAsync(TcpListener listener, CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                TcpClient client = null;
                bool acceptFailed = false;
                try
                {
                    client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (InvalidOperationException)
                {
                    break;
                }
                catch (SocketException ex)
                {
                    if (token.IsCancellationRequested)
                    {
                        break;
                    }

                    _log.Warn("接受连接时出错：" + ex.Message);
                    acceptFailed = true;
                }

                if (acceptFailed)
                {
                    try
                    {
                        await Task.Delay(200, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    continue;
                }
                if (client == null)
                {
                    continue;
                }

                try
                {
                    client.NoDelay = true;
                }
                catch
                {
                }

                int backendPort = _backendSelector();
                if (backendPort <= 0 || backendPort == _listenPort)
                {
                    LogNoBackendThrottled();
                    try
                    {
                        client.Close();
                    }
                    catch
                    {
                    }
                    continue;
                }

                int connectionId = Interlocked.Increment(ref _nextConnectionId);
                Task ignored = Task.Run(() => HandleClientAsync(connectionId, client, backendPort, token));
            }
        }

        private void LogNoBackendThrottled()
        {
            long now = DateTime.UtcNow.Ticks;
            long last = Interlocked.Read(ref _lastNoBackendLogTicks);
            if (now - last < TimeSpan.TicksPerSecond * 5)
            {
                return;
            }
            if (Interlocked.CompareExchange(ref _lastNoBackendLogTicks, now, last) != last)
            {
                return;
            }
            _log.Warn("新连接被快速关闭：当前没有可用的堡垒机隧道端口。");
        }

        private async Task HandleClientAsync(
            int connectionId,
            TcpClient client,
            int backendPort,
            CancellationToken token)
        {
            TcpClient backend = null;
            bool registered = false;
            ActiveRelayConnection connection = new ActiveRelayConnection();
            connection.Id = connectionId;
            connection.BackendPort = backendPort;
            connection.Client = client;

            try
            {
                using (client)
                {
                    backend = new TcpClient();
                    backend.NoDelay = true;
                    connection.Backend = backend;
                    using (backend)
                    {
                        Task connectTask = backend.ConnectAsync(IPAddress.Loopback, backendPort);
                        Task timeoutTask = Task.Delay(3000, token);
                        Task completed = await Task.WhenAny(connectTask, timeoutTask).ConfigureAwait(false);
                        if (completed != connectTask)
                        {
                            token.ThrowIfCancellationRequested();
                            throw new TimeoutException("连接本地隧道端口超时。");
                        }
                        await connectTask.ConfigureAwait(false);
                        if (token.IsCancellationRequested)
                        {
                            return;
                        }

                        _connections[connectionId] = connection;
                        registered = true;
                        Interlocked.Increment(ref _activeCount);
                        Interlocked.Increment(ref _totalConnections);
                        _log.Info(string.Format(
                            CultureInfo.InvariantCulture,
                            "连接 #{0} 已建立：127.0.0.1:{1} -> 127.0.0.1:{2}。",
                            connectionId,
                            _listenPort,
                            backendPort));

                        using (CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(token))
                        {
                            Task up = PumpAsync(
                                client.GetStream(),
                                backend.GetStream(),
                                backend.Client,
                                linked.Token,
                                connection,
                                true);
                            Task down = PumpAsync(
                                backend.GetStream(),
                                client.GetStream(),
                                client.Client,
                                linked.Token,
                                connection,
                                false);
                            Task first = await Task.WhenAny(up, down).ConfigureAwait(false);
                            if (first.IsFaulted || first.IsCanceled)
                            {
                                linked.Cancel();
                            }
                            try
                            {
                                await Task.WhenAll(up, down).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException)
                            {
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested)
                {
                    _log.Warn(string.Format(
                        CultureInfo.InvariantCulture,
                        "连接 #{0} 失败（后端 127.0.0.1:{1}）：{2}: {3}",
                        connectionId,
                        backendPort,
                        ex.GetType().Name,
                        ex.Message));
                }
            }
            finally
            {
                if (registered)
                {
                    ActiveRelayConnection removed;
                    if (_connections.TryRemove(connectionId, out removed))
                    {
                        Interlocked.Decrement(ref _activeCount);
                    }

                    _log.Info(string.Format(
                        CultureInfo.InvariantCulture,
                        "连接 #{0} 已关闭：上行 {1} 字节，下行 {2} 字节。",
                        connectionId,
                        Interlocked.Read(ref connection.BytesClientToBackend),
                        Interlocked.Read(ref connection.BytesBackendToClient)));
                }

                if (backend != null)
                {
                    try
                    {
                        backend.Close();
                    }
                    catch
                    {
                    }
                }
            }
        }

        private static async Task PumpAsync(
            NetworkStream source,
            NetworkStream destination,
            Socket destinationSocket,
            CancellationToken token,
            ActiveRelayConnection connection,
            bool clientToBackend)
        {
            byte[] buffer = new byte[32768];
            try
            {
                while (true)
                {
                    int read = await source.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }

                    await destination.WriteAsync(buffer, 0, read, token).ConfigureAwait(false);
                    if (clientToBackend)
                    {
                        Interlocked.Add(ref connection.BytesClientToBackend, read);
                    }
                    else
                    {
                        Interlocked.Add(ref connection.BytesBackendToClient, read);
                    }
                }
            }
            finally
            {
                try
                {
                    destinationSocket.Shutdown(SocketShutdown.Send);
                }
                catch
                {
                }
            }
        }

        public Dictionary<int, int> GetActiveBackendCounts()
        {
            Dictionary<int, int> counts = new Dictionary<int, int>();
            foreach (ActiveRelayConnection connection in _connections.Values)
            {
                int existing;
                counts.TryGetValue(connection.BackendPort, out existing);
                counts[connection.BackendPort] = existing + 1;
            }
            return counts;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            bool wasStarted = _listener != null;
            _listening = false;
            try
            {
                if (_cts != null)
                {
                    _cts.Cancel();
                }
            }
            catch
            {
            }
            try
            {
                if (_listener != null)
                {
                    _listener.Stop();
                }
            }
            catch
            {
            }

            foreach (ActiveRelayConnection connection in _connections.Values)
            {
                try
                {
                    if (connection.Client != null)
                    {
                        connection.Client.Close();
                    }
                }
                catch
                {
                }
                try
                {
                    if (connection.Backend != null)
                    {
                        connection.Backend.Close();
                    }
                }
                catch
                {
                }
            }

            try
            {
                if (_acceptLoop != null)
                {
                    _acceptLoop.Wait(1500);
                }
            }
            catch
            {
            }
            try
            {
                if (_cts != null)
                {
                    _cts.Dispose();
                }
            }
            catch
            {
            }

            if (wasStarted)
            {
                _log.Info(string.Format(
                    CultureInfo.InvariantCulture,
                    "固定入口 127.0.0.1:{0} 已停止。",
                    _listenPort));
            }
        }
    }

    public static class AutoStartManager
    {
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string ValueName = "Moon";

        public static bool IsEnabled()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
                {
                    if (key == null)
                    {
                        return false;
                    }
                    object value = key.GetValue(ValueName);
                    return value != null && !string.IsNullOrWhiteSpace(value.ToString());
                }
            }
            catch
            {
                return false;
            }
        }

        public static void SetEnabled(bool enabled, string executablePath)
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKeyPath))
            {
                if (key == null)
                {
                    throw new InvalidOperationException("无法打开当前用户的启动项注册表位置。");
                }

                if (enabled)
                {
                    key.SetValue(ValueName, "\"" + executablePath + "\" --minimized", RegistryValueKind.String);
                }
                else
                {
                    key.DeleteValue(ValueName, false);
                }
            }
        }
    }
}
