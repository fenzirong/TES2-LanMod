using Mono.Cecil;
using Mono.Cecil.Cil;

// 把 `call LanModLoader.Bootstrap::Init()` 注入到 Assembly-CSharp 的 <Module>::.cctor。
// 用法: InjectBootstrap <Assembly-CSharp.dll> <LanModLoader.dll> <输出路径>
class P
{
    static int Main(string[] a)
    {
        if (a.Length < 3) { Console.WriteLine("用法: InjectBootstrap <Assembly-CSharp.dll> <LanModLoader.dll> <out>"); return 2; }
        string target = a[0], loader = a[1], outPath = a[2];
        string targetTypeName = a.Length > 3 ? a[3] : null;
        string targetMethodName = a.Length > 4 ? a[4] : null;

        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(Path.GetDirectoryName(Path.GetFullPath(target)));
        var asm = AssemblyDefinition.ReadAssembly(target, new ReaderParameters { ReadWrite = false, AssemblyResolver = resolver });
        var mod = asm.MainModule;

        MethodDefinition host;
        if (targetTypeName == null)
        {
            var moduleType = mod.Types.FirstOrDefault(t => t.Name == "<Module>");
            if (moduleType == null) { Console.WriteLine("找不到 <Module>"); return 1; }
            host = moduleType.Methods.FirstOrDefault(m => m.Name == ".cctor" && m.IsStatic);
            if (host == null)
            {
                host = new MethodDefinition(".cctor",
                    MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig
                    | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName, mod.TypeSystem.Void);
                host.Body = new MethodBody(host);
                host.Body.GetILProcessor().Emit(OpCodes.Ret);
                moduleType.Methods.Add(host);
            }
        }
        else
        {
            var tt = mod.GetType(targetTypeName);
            if (tt == null) { Console.WriteLine("找不到类型 " + targetTypeName); return 1; }
            host = tt.Methods.FirstOrDefault(m => m.Name == targetMethodName && m.HasBody);
            if (host == null) { Console.WriteLine("找不到方法 " + targetTypeName + "::" + targetMethodName); return 1; }
        }
        Console.WriteLine($"注入点: {host.DeclaringType.FullName}::{host.Name}()");

        // 从 loader 程序集取出 Bootstrap.Init
        var loaderAsm = AssemblyDefinition.ReadAssembly(loader);
        var bs = loaderAsm.MainModule.GetType("LanModLoader.Bootstrap");
        if (bs == null) { Console.WriteLine("loader 里没有 LanModLoader.Bootstrap"); return 1; }
        string entryName = a.Length > 5 ? a[5] : "Tick";
        var init = bs.Methods.FirstOrDefault(m => m.Name == entryName && m.IsStatic && m.Parameters.Count == 0);
        if (init == null) { Console.WriteLine("找不到 Bootstrap." + entryName + "()"); return 1; }

        var imported = mod.ImportReference(init);
        Console.WriteLine($"目标方法: {imported.DeclaringType.FullName}::{imported.Name}()");

        var il = host.Body.GetILProcessor();
        var first = host.Body.Instructions[0];
        // Bootstrap.Init() 内部自带 try/catch
        il.InsertBefore(first, il.Create(OpCodes.Call, imported));

        asm.Write(outPath);
        Console.WriteLine($"已注入调用 -> {outPath}");
        return 0;
    }
}