using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;

namespace TES2.LanMod
{
    public sealed class PhotonEndpoint
    {
        public string Ip = "";
        public int Port;
        public bool IsLocal;

        public override string ToString()
        {
            return Ip + ":" + Port + (IsLocal ? "  (本机)" : "");
        }
    }

    /// <summary>
    /// 扫描局域网里已在跑的 Photon Server，让玩家不用手填 IP。
    /// 探测方式：对 <ip>:<port> 做 150ms TCP 连接测试
    /// （Photon Server 的 LoadBalancing 默认同时监听 TCP 4530/4531 与 UDP 5055/5056，
    ///  TCP 能连上就说明服务端活着，比 UDP 打洞探测可靠）。
    ///
    /// 线程模型：Scan 会开线程池探测，但等待永远有上界（每批 + 总超时），
    /// 任何一个 worker 抛异常或缺席都不会把调用线程永久挂住。
    /// </summary>
    public static class PhotonAuto
    {
        public const string DefaultProbePorts = "4530,5055";

        /// <summary>整轮扫描的总超时（毫秒）。默认 9 秒。</summary>
        public const int DefaultTotalTimeoutMs = 9000;

        const int MaxTargets = 2048;
        const int BatchSize = 48;

        static readonly object _reportLock = new object();
        static string _lastReport = "";
        static volatile bool _cancelled;

        /// <summary>最近一次扫描报告（锁保护，跨线程可安全读取）。</summary>
        public static string LastReport { get { lock (_reportLock) return _lastReport; } }

        /// <summary>是否已被 Cancel() 中止。</summary>
        public static bool Cancelled { get { return _cancelled; } }

        /// <summary>请求中止正在进行的扫描；下一次 Scan 会自动复位。</summary>
        public static void Cancel() { _cancelled = true; }

        static void SetReport(string text) { lock (_reportLock) _lastReport = text ?? ""; }

        /// <summary>默认总超时的便捷重载。</summary>
        public static List<PhotonEndpoint> Scan(string portsCsv, int timeoutMs, ILog log)
        {
            return Scan(portsCsv, timeoutMs, DefaultTotalTimeoutMs, log);
        }

        /// <summary>
        /// 扫描局域网服务端。timeoutMs = 单个目标超时，totalTimeoutMs = 整轮预算。
        /// </summary>
        public static List<PhotonEndpoint> Scan(string portsCsv, int timeoutMs, int totalTimeoutMs, ILog log)
        {
            if (log == null) log = NullLog.Instance;

            var found = new List<PhotonEndpoint>();
            if (timeoutMs < 50) timeoutMs = 50;
            if (totalTimeoutMs < timeoutMs) totalTimeoutMs = timeoutMs;

            _cancelled = false;

            int[] ports = ParsePorts(portsCsv);
            if (ports.Length == 0) { SetReport("端口配置无效"); return found; }

            string[] ips = CollectTargets(log);
            int total = ips.Length * ports.Length;
            SetReport("扫描 " + ips.Length + " 个地址 x " + ports.Length + " 个端口");
            log.Info("[auto] " + LastReport + "（每个 " + timeoutMs + "ms，总超时 " + totalTimeoutMs + "ms）");

            long deadline = NowMs() + totalTimeoutMs;

            var tasks = new List<TaskSlot>(total);
            for (int i = 0; i < ips.Length; i++)
            {
                for (int p = 0; p < ports.Length; p++)
                {
                    var slot = new TaskSlot();
                    slot.Ip = ips[i];
                    slot.Port = ports[p];
                    slot.TimeoutMs = timeoutMs;
                    slot.DeadlineMs = deadline;
                    tasks.Add(slot);
                }
            }

            // 分批并发，避免一次打开上千个 socket；每批一个独立事件，避免跨批误唤醒
            var batchEvents = new List<ManualResetEvent>();
            for (int start = 0; start < tasks.Count; start += BatchSize)
            {
                if (_cancelled) { log.Warn("[auto] 扫描被 Cancel() 中止"); break; }

                int end = Math.Min(start + BatchSize, tasks.Count);
                var done = new ManualResetEvent(false);
                batchEvents.Add(done);

                for (int i = start; i < end; i++)
                {
                    var slot = tasks[i];
                    slot.Done = done;
                    slot.DoneCount = 1;
                    try
                    {
                        ThreadPool.QueueUserWorkItem(Worker, slot);
                    }
                    catch (Exception e)
                    {
                        // 排队失败时 worker 永远不会跑，必须在这里把计数减掉，
                        // 否则 WaitOne 会一直等一个不存在的 worker。
                        slot.Ok = false;
                        if (Interlocked.Decrement(ref slot.DoneCount) == 0)
                        {
                            try { done.Set(); }
                            catch (Exception) { /* 事件已释放 */ }
                        }
                        log.Warn("[auto] 排队探测 " + slot.Ip + ":" + slot.Port + " 失败: " + e.Message);
                    }
                }

                long remain = deadline - NowMs();
                if (remain < 0) remain = 0;
                if (!done.WaitOne((int)Math.Min(remain, int.MaxValue), false))
                {
                    log.Warn("[auto] 本轮探测等待超时（总预算 " + totalTimeoutMs + "ms 已用尽），先收集已完成结果");
                }
            }

            for (int i = 0; i < tasks.Count; i++)
            {
                var t = tasks[i];
                if (!t.Ok) continue;
                var ep = new PhotonEndpoint();
                ep.Ip = t.Ip;
                ep.Port = t.Port;
                ep.IsLocal = t.Ip == "127.0.0.1" || IsLocalAddress(t.Ip);
                found.Add(ep);
            }

            for (int i = 0; i < batchEvents.Count; i++)
            {
                // 迟到的 worker 可能还持有事件引用，Set() 里的 try/catch 已兜住
                try { batchEvents[i].Close(); }
                catch (Exception e) { log.Debug("[auto] 释放批次事件失败: " + e.Message); }
            }

            // 本机优先，其次 4530 优先
            found.Sort(delegate (PhotonEndpoint a, PhotonEndpoint b)
            {
                if (a.IsLocal != b.IsLocal) return a.IsLocal ? -1 : 1;
                if (a.Port != b.Port) return a.Port.CompareTo(b.Port);
                return string.CompareOrdinal(a.Ip, b.Ip);
            });

            SetReport(found.Count == 0
                ? "扫描 " + total + " 个端口无响应（服务端没开？）"
                : "找到 " + found.Count + " 个候选，首选 " + found[0]);
            log.Info("[auto] " + LastReport);
            return found;
        }

        /// <summary>探测线程体：无论如何都保证 DoneCount 递减。</summary>
        static void Worker(object state)
        {
            var s = (TaskSlot)state;
            try
            {
                int timeout = s.TimeoutMs;
                long remain = s.DeadlineMs - NowMs();
                if (remain < timeout) timeout = (int)(remain < 1 ? 1 : remain);
                s.Ok = TryConnect(s.Ip, s.Port, timeout);
            }
            catch (Exception)
            {
                s.Ok = false;
            }
            finally
            {
                if (Interlocked.Decrement(ref s.DoneCount) == 0 && s.Done != null)
                {
                    try { s.Done.Set(); }
                    catch (Exception) { /* 批次事件可能已被释放，忽略 */ }
                }
            }
        }

        static int[] ParsePorts(string csv)
        {
            if (string.IsNullOrEmpty(csv)) return new int[] { 4530, 5055 };
            string[] parts = csv.Split(',');
            var list = new List<int>();
            for (int i = 0; i < parts.Length; i++)
            {
                int p;
                if (int.TryParse(parts[i].Trim(), out p) && p > 0 && p < 65536 && !list.Contains(p)) list.Add(p);
            }
            return list.ToArray();
        }

        static bool TryConnect(string ip, int port, int timeoutMs)
        {
            Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                s.Blocking = false;
                IAsyncResult ar = s.BeginConnect(new IPEndPoint(IPAddress.Parse(ip), port), null, null);
                if (!ar.AsyncWaitHandle.WaitOne(timeoutMs, false)) return false;
                s.EndConnect(ar);
                return true;
            }
            catch (Exception)
            {
                // 热路径（上千次连接尝试），这里刻意不记日志以免刷屏
                return false;
            }
            finally
            {
                try { s.Close(); }
                catch (Exception) { /* socket 已关闭 */ }
            }
        }

        static string[] CollectTargets(ILog log)
        {
            var list = new List<string>();
            list.Add("127.0.0.1");

            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        if (ua.IPv4Mask == null) continue;
                        byte[] ip = ua.Address.GetAddressBytes();
                        byte[] mask = ua.IPv4Mask.GetAddressBytes();

                        // 只扫实际子网，且限制规模（/16 会爆，退化成 /24）
                        int hostBits = 0;
                        for (int i = 0; i < 4; i++)
                            for (int b = 0; b < 8; b++)
                                if ((mask[i] & (1 << b)) == 0) hostBits++;

                        byte[] useMask = mask;
                        if (hostBits > 8)
                        {
                            useMask = new byte[] { 255, 255, 255, 0 };
                            hostBits = 8;
                        }
                        if (hostBits == 0) continue;

                        uint baseIp = (uint)((ip[0] << 24) | (ip[1] << 16) | (ip[2] << 8) | ip[3]);
                        uint m = (uint)((useMask[0] << 24) | (useMask[1] << 16) | (useMask[2] << 8) | useMask[3]);
                        uint net = baseIp & m;
                        uint bcast = net | ~m;

                        for (uint a = net + 1; a < bcast; a++)
                        {
                            if (list.Count >= MaxTargets) break;
                            string s = ((a >> 24) & 0xFF) + "." + ((a >> 16) & 0xFF) + "." + ((a >> 8) & 0xFF) + "." + (a & 0xFF);
                            if (!list.Contains(s)) list.Add(s);
                        }
                        if (list.Count >= MaxTargets) break;
                    }
                    if (list.Count >= MaxTargets) break;
                }
            }
            catch (Exception e)
            {
                if (log != null) log.Warn("[auto] 枚举网卡失败，回退到仅扫描本机: " + e.Message);
            }
            return list.ToArray();
        }

        public static bool IsLocalAddress(string ip)
        {
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                        if (ua.Address.ToString() == ip) return true;
                }
            }
            catch (Exception)
            {
                // 纯信息性判定，失败就当作非本机，不刷日志
            }
            return false;
        }

        static long NowMs() { return DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond; }

        sealed class TaskSlot
        {
            public string Ip;
            public int Port;
            public bool Ok;
            public int TimeoutMs;
            public long DeadlineMs;
            public ManualResetEvent Done;
            public int DoneCount = 1;
        }
    }
}
