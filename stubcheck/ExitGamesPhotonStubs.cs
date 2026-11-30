// ============================================================================
// ExitGames.Client.Photon 最小桩 —— 只服务 stubcheck 离线编译校验
// ============================================================================
// 为什么需要：
//   src/PhotonServer/PhotonLiteServer.cs 直接引用真实 Photon 类型
//   （Hashtable / Protocol16 / StreamBuffer / OperationRequest / OperationResponse / EventData），
//   而 src/Plugin.cs 又调用 PhotonLiteServer，所以校验 src 必须能编译到它。
//   为了在没有游戏 / BepInEx 的机器上也能跑 `build.ps1 -CheckOnly`，
//   这里给出一份签名齐全、实现为空的桩。
//
// 注意：真实构建（TES2LanMod.csproj / core / server / test）引用的是
//       游戏 Managed 目录里的真 Photon3Unity3D.dll，不会用到本文件。
//       如果在真实工程里看到这些类型的重复定义，说明本文件被误加进了别的工程。
//
// 维护约定：添加新成员时只补签名，方法体留空（本工程只编译、不运行）。
// ============================================================================
using System;
using System.Collections.Generic;

namespace ExitGames.Client.Photon
{
    /// <summary>
    /// Photon 的 Hashtable（Dictionary&lt;object, object&gt; 子类）。
    /// src/PhotonServer/PhotonLiteServer.cs 用别名 PhotonHashtable 引用它，
    /// 客户端会把 Parameters[252]/[249] 强转成这个类型，所以名字与基类必须完全一致。
    /// </summary>
    public class Hashtable : System.Collections.Generic.Dictionary<object, object> { }

    /// <summary>Photon 的二进制读写缓冲（桩：只保证可构造、可取字节）。</summary>
    public class StreamBuffer : IDisposable
    {
        public StreamBuffer() { }
        public StreamBuffer(byte[] buffer) { }

        public byte[] ToArray() { return new byte[0]; }
        public void Dispose() { }
    }

    /// <summary>操作请求（客户端到服务端）。</summary>
    public class OperationRequest
    {
        public byte OperationCode;
        public Dictionary<byte, object> Parameters;
    }

    /// <summary>操作响应（服务端到客户端）。</summary>
    public class OperationResponse
    {
        public byte OperationCode;
        public short ReturnCode;
        public string DebugMessage;
        public Dictionary<byte, object> Parameters;
    }

    /// <summary>事件数据（RaiseEvent）。</summary>
    public class EventData
    {
        public byte Code;
        public Dictionary<byte, object> Parameters;
    }

    /// <summary>Photon 协议 16 编解码器（桩：方法体为空）。</summary>
    public class Protocol16
    {
        public OperationRequest DeserializeOperationRequest(StreamBuffer d)
        {
            return new OperationRequest();
        }

        public void SerializeEventData(StreamBuffer d, EventData ev, bool setKey) { }

        public void SerializeOperationResponse(StreamBuffer d, OperationResponse resp, bool setKey) { }
    }
}
