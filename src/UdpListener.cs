using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace TES2.LanMod
{
    /// <summary>
    /// 一个 UDP socket + 一条接收线程。收包在后台线程，只做「入队 / 分发」，
    /// 任何 Unity API 调用都必须由上层在主线程 Tick 里完成。
    /// </summary>
    public sealed class UdpListener : IDisposable
    {
        readonly ILog _log;
        Socket _sock;
        Thread _rx;
        volatile bool _closed;
        EndPoint _from = new IPEndPoint(IPAddress.Any, 0);
        readonly byte[] _buf = new byte[4096];

        /// <summary>后台线程触发：(数据, 长度, 来源)。</summary>
        public event Action<byte[], int, IPEndPoint> OnDatagram;

        public int LocalPort { get; private set; }
        public bool Bound { get { return _sock != null; } }

        public UdpListener(ILog log) { _log = log ?? NullLog.Instance; }

        public void Bind(int port)
        {
            if (_sock != null) return;
            _sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _sock.EnableBroadcast = true;
            _sock.ExclusiveAddressUse = false;
            _sock.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _sock.ReceiveTimeout = 250;
            _sock.Bind(new IPEndPoint(IPAddress.Any, port));
            LocalPort = ((IPEndPoint)_sock.LocalEndPoint).Port;
            _closed = false;
            _rx = new Thread(RxLoop);
            _rx.IsBackground = true;
            _rx.Name = "TES2LanUdp";
            _rx.Start();
            _log.Info("[lan] UDP 监听 0.0.0.0:" + LocalPort);
        }

        void RxLoop()
        {
            while (!_closed)
            {
                try
                {
                    int n = _sock.ReceiveFrom(_buf, ref _from);
                    if (n <= 0) continue;
                    byte[] copy = new byte[n];
                    Buffer.BlockCopy(_buf, 0, copy, 0, n);
                    var h = OnDatagram;
                    if (h != null)
                    {
                        try { h(copy, n, (IPEndPoint)_from); }
                        catch (Exception e) { _log.Error("[lan] datagram handler: " + e.Message); }
                    }
                }
                catch (SocketException se)
                {
                    if (se.SocketErrorCode == SocketError.TimedOut) continue;
                    if (_closed) break;
                    Thread.Sleep(10);
                }
                catch (ObjectDisposedException) { break; }
                catch (Exception e)
                {
                    if (_closed) break;
                    _log.Warn("[lan] rx: " + e.Message);
                    Thread.Sleep(20);
                }
            }
        }

        public void SendTo(byte[] data, int len, IPEndPoint to)
        {
            if (_sock == null) return;
            try { _sock.SendTo(data, 0, len, SocketFlags.None, to); }
            catch (Exception e) { if (!_closed) _log.Warn("[lan] send: " + e.Message); }
        }

        public void Dispose()
        {
            _closed = true;
            try { if (_sock != null) _sock.Close(); } catch { }
            _sock = null;
        }
    }
}
