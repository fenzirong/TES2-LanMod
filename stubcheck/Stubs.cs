// 仅用于离线编译校验的最小 API 桩。
// 真实构建用游戏目录里的 BepInEx.dll / 0Harmony.dll / UnityEngine.dll。
using System;
using System.Reflection;

namespace UnityEngine
{
    public class Object { }
    public class Component : Object { }
    public class Behaviour : Component { }
    public class MonoBehaviour : Behaviour { }

    public struct Vector3
    {
        public float x, y, z;
        public Vector3(float x, float y, float z) { this.x = x; this.y = y; this.z = z; }
        public static Vector3 zero { get { return new Vector3(0, 0, 0); } }
    }

    public struct Rect
    {
        public float x, y, width, height;
        public Rect(float x, float y, float w, float h) { this.x = x; this.y = y; width = w; height = h; }
    }

    public static class Mathf
    {
        public static float Atan2(float y, float x) { return (float)Math.Atan2(y, x); }
    }

    public static class Time
    {
        public static float deltaTime { get { return 0.016f; } }
        public static float realtimeSinceStartup { get { return 0f; } }
    }

    public enum KeyCode { None = 0, F1 = 1, F2 = 2, F3 = 3, F4 = 4, F5 = 5, F6 = 6, F7 = 7, F8 = 8, F9 = 9, F10 = 10, F11 = 11, F12 = 12 }

    public static class Input
    {
        public static bool GetKeyDown(KeyCode k) { return false; }
        public static bool GetKey(KeyCode k) { return false; }
    }

    public static class GUI
    {
        public static void Box(Rect r, string text) { }
        public static void Label(Rect r, string text) { }
        public static bool Button(Rect r, string text) { return false; }
    }

    public static class Screen
    {
        public static int width { get { return 1920; } }
        public static int height { get { return 1080; } }
    }

    public static class Debug
    {
        public static void Log(object o) { }
        public static void LogWarning(object o) { }
        public static void LogError(object o) { }
    }
}

namespace BepInEx
{
    [AttributeUsage(AttributeTargets.Class)]
    public class BepInPlugin : Attribute
    {
        public BepInPlugin(string guid, string name, string version) { }
    }

    [AttributeUsage(AttributeTargets.Class)]
    public class BepInProcess : Attribute
    {
        public BepInProcess(string processName) { }
    }

    [AttributeUsage(AttributeTargets.Class)]
    public class BepInDependency : Attribute
    {
        public BepInDependency(string guid) { }
    }

    public static class Paths
    {
        public static string PluginPath = "BepInEx/plugins";
        public static string ConfigPath = "BepInEx/config";
    }

    public class BaseUnityPlugin : UnityEngine.MonoBehaviour
    {
        public BepInEx.Logging.ManualLogSource Logger = new BepInEx.Logging.ManualLogSource();
        public BepInEx.Configuration.ConfigFile Config = new BepInEx.Configuration.ConfigFile();
    }
}

namespace BepInEx.Logging
{
    public class ManualLogSource
    {
        public void LogInfo(object data) { }
        public void LogWarning(object data) { }
        public void LogError(object data) { }
        public void LogDebug(object data) { }
    }
}

namespace BepInEx.Configuration
{
    public class ConfigEntry<T>
    {
        public T Value;
        public ConfigEntry(T v) { Value = v; }
    }

    public class ConfigFile
    {
        public ConfigEntry<T> Bind<T>(string section, string key, T defaultValue, string description)
        {
            return new ConfigEntry<T>(defaultValue);
        }
    }
}

namespace HarmonyLib
{
    public class HarmonyMethod
    {
        public MethodInfo method;
        public HarmonyMethod(MethodInfo m) { method = m; }
        public HarmonyMethod(Type type, string name) { method = type.GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public); }
    }

    public class Harmony
    {
        public Harmony(string id) { }
        public MethodInfo Patch(MethodInfo original, HarmonyMethod prefix, HarmonyMethod postfix, HarmonyMethod transpiler)
        {
            return original;
        }
        public void UnpatchSelf() { }
        public void UnpatchAll() { }
    }
}
