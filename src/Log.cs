using System;

namespace TES2.LanMod
{
    /// <summary>
    /// 极小日志抽象：核心网络模块不依赖 Unity / BepInEx，方便离线编译校验。
    /// 运行时由 Plugin 注入 BepInEx 的 ManualLogSource。
    /// </summary>
    public interface ILog
    {
        void Info(string msg);
        void Warn(string msg);
        void Error(string msg);
        void Debug(string msg);
    }

    public sealed class NullLog : ILog
    {
        public static readonly NullLog Instance = new NullLog();
        public void Info(string msg) { }
        public void Warn(string msg) { }
        public void Error(string msg) { }
        public void Debug(string msg) { }
    }

    public sealed class DelegateLog : ILog
    {
        readonly Action<string> _info, _warn, _error, _debug;

        public DelegateLog(Action<string> info, Action<string> warn, Action<string> error, Action<string> debug)
        {
            _info = info ?? delegate { };
            _warn = warn ?? delegate { };
            _error = error ?? delegate { };
            _debug = debug ?? delegate { };
        }

        public void Info(string msg) { _info(msg); }
        public void Warn(string msg) { _warn(msg); }
        public void Error(string msg) { _error(msg); }
        public void Debug(string msg) { _debug(msg); }
    }
}
