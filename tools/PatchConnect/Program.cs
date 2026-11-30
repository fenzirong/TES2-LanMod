using Mono.Cecil;
using Mono.Cecil.Cil;

// 把 NetworkingPeer.Connect(string, ...) 的 serverAddress 参数强制改成局域网地址。
// 游戏的连接路径是 ConnectToRegion(cn) -> ns-cn.exitgames.com:5058，
// 改 ServerSettings 无效，必须在最底层改写目标地址。
// 用法: PatchConnect <Assembly-CSharp.dll> <out.dll> [host:port]
class P
{
    static int Main(string[] a)
    {
        string src = a[0], outPath = a[1];
        string endpoint = a.Length > 2 ? a[2] : "127.0.0.1:5055";

        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(Path.GetDirectoryName(Path.GetFullPath(src)));
        if (a.Length > 3) resolver.AddSearchDirectory(a[3]);
        var asm = AssemblyDefinition.ReadAssembly(src, new ReaderParameters { AssemblyResolver = resolver });
        var mod = asm.MainModule;

        var np = mod.GetType("NetworkingPeer");
        if (np == null) { Console.WriteLine("找不到 NetworkingPeer"); return 1; }

        int patched = 0, skipped = 0;
        foreach (var m in np.Methods)
        {
            if (m.Name != "Connect" || !m.HasBody) continue;
            if (m.Parameters.Count < 2) { skipped++; continue; }
            if (m.Parameters[0].ParameterType.FullName != "System.String") { skipped++; continue; }

            var il = m.Body.GetILProcessor();
            var first = m.Body.Instructions[0];
            // 强制改写第一个参数
            il.InsertBefore(first, il.Create(OpCodes.Ldstr, endpoint));
            il.InsertBefore(first, il.Create(OpCodes.Starg, m.Parameters[0]));
            // 若方法有局部变量栈需要初始化，插在第一条指令前依然安全（参数赋值不依赖局部变量）
            patched++;
            Console.WriteLine($"  已改写 {m.Name}({string.Join(",", m.Parameters.Select(p => p.ParameterType.Name))}) -> {endpoint}");
        }

        if (patched == 0) { Console.WriteLine("没有可改写的方法"); return 1; }
        asm.Write(outPath);
        Console.WriteLine($"完成：{patched} 个方法，跳过 {skipped} 个 -> {outPath}");
        return 0;
    }
}