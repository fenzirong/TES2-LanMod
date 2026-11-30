using Mono.Cecil;
using Mono.Cecil.Cil;

// 往 Assembly-CSharp 的 <Module>::.cctor 里插一条 File.AppendAllText，
// 用来验证「改游戏程序集」这条路能不能真正执行到。
class P
{
    static int Main(string[] a)
    {
        string dll = a[0];
        string markerPath = a[1];
        string markerText = a.Length > 2 ? a[2] : "injected";

        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(Path.GetDirectoryName(Path.GetFullPath(dll)));
        var asm = AssemblyDefinition.ReadAssembly(dll, new ReaderParameters { ReadWrite = false, AssemblyResolver = resolver });
        var mod = asm.MainModule;

        var moduleType = mod.Types.FirstOrDefault(t => t.Name == "<Module>");
        if (moduleType == null) { Console.WriteLine("找不到 <Module>"); return 1; }

        // 构造 System.IO.File::AppendAllText(string,string)
        var corelib = mod.TypeSystem.CoreLibrary;
        var fileType = new TypeReference("System.IO", "File", mod, corelib);
        var append = new MethodReference("AppendAllText", mod.TypeSystem.Void, fileType) { HasThis = false };
        append.Parameters.Add(new ParameterDefinition(mod.TypeSystem.String));
        append.Parameters.Add(new ParameterDefinition(mod.TypeSystem.String));

        var cctor = moduleType.Methods.FirstOrDefault(m => m.Name == ".cctor" && m.IsStatic);
        bool created = false;
        if (cctor == null)
        {
            cctor = new MethodDefinition(".cctor",
                MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig
                | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                mod.TypeSystem.Void);
            cctor.Body = new MethodBody(cctor);
            var i0 = cctor.Body.GetILProcessor();
            i0.Emit(OpCodes.Ret);
            moduleType.Methods.Add(cctor);
            created = true;
        }

        var il = cctor.Body.GetILProcessor();
        var ret = cctor.Body.Instructions.LastOrDefault(i => i.OpCode == OpCodes.Ret);
        if (ret == null) { il.Emit(OpCodes.Ret); ret = cctor.Body.Instructions.Last(); }

        il.InsertBefore(ret, il.Create(OpCodes.Ldstr, markerPath));
        il.InsertBefore(ret, il.Create(OpCodes.Ldstr, markerText + Environment.NewLine));
        il.InsertBefore(ret, il.Create(OpCodes.Call, append));

        string outPath = a.Length > 3 ? a[3] : Path.Combine(Path.GetTempPath(), "Assembly-CSharp.patched.dll");
        asm.Write(outPath);
        Console.WriteLine($".cctor {(created ? "已创建" : "已存在")}，注入完成 -> {outPath}");
        return 0;
    }
}