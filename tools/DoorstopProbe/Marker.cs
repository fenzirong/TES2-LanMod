using System;
using System.IO;

namespace TES2LanMod.Probe
{
    internal static class Probe
    {
        internal static void Touch(string tag)
        {
            try
            {
                string dir = Path.Combine(Path.GetTempPath(), "tes2-doorstop-probe");
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + tag +
                              "  mono=" + Environment.Version + "  cwd=" + Environment.CurrentDirectory;
                File.AppendAllText(Path.Combine(dir, "probe.log"), line + Environment.NewLine);
            }
            catch { }
        }
    }
}

// doorstop 4.x 约定
namespace Doorstop
{
    public class Entrypoint
    {
        public static void Start()
        {
            TES2LanMod.Probe.Probe.Touch("Doorstop.Entrypoint.Start (doorstop 4.x)");
        }
    }
}

// doorstop 3.x 约定
namespace Preloader
{
    public class Entrypoint
    {
        public static void Start()
        {
            TES2LanMod.Probe.Probe.Touch("Preloader.Entrypoint.Start (doorstop 3.x)");
        }
    }
}