using Mono.Cecil;
using Mono.Cecil.Cil;
using System.Text;

class P
{
    static void Main(string[] a)
    {
        string dll = a[0];
        string filterType = a.Length > 1 ? a[1] : "";
        string filterMethod = a.Length > 2 ? a[2] : "";
        string outPath = a.Length > 3 ? a[3] : "il_dump.txt";

        var asm = AssemblyDefinition.ReadAssembly(dll);
        var sb = new StringBuilder();
        int types = 0, methods = 0;

        foreach (var t in asm.MainModule.Types)
            Dump(t, ref types, ref methods, filterType, filterMethod, sb);

        File.WriteAllText(outPath, sb.ToString(), Encoding.UTF8);
        Console.WriteLine($"types={types} methods={methods} -> {outPath}");
    }

    static void Dump(TypeDefinition t, ref int types, ref int methods, string ft, string fm, StringBuilder sb)
    {
        types++;
        if (t.IsEnum && (string.IsNullOrEmpty(ft) || t.FullName.IndexOf(ft, StringComparison.OrdinalIgnoreCase) >= 0))
        {
            sb.AppendLine($"=== ENUM {t.FullName} ===");
            foreach (var f in t.Fields)
            {
                if (!f.HasConstant) continue;
                sb.AppendLine($"  {f.Name} = {f.Constant}");
            }
            sb.AppendLine();
        }
        bool typeMatch = string.IsNullOrEmpty(ft) || t.FullName.IndexOf(ft, StringComparison.OrdinalIgnoreCase) >= 0;

        foreach (var m in t.Methods)
        {
            if (!m.HasBody) continue;
            bool mm = typeMatch && (string.IsNullOrEmpty(fm) || m.Name.IndexOf(fm, StringComparison.OrdinalIgnoreCase) >= 0);
            if (!mm) continue;
            methods++;
            sb.AppendLine($"=== {t.FullName}::{m.Name}({string.Join(", ", m.Parameters.Select(p => p.ParameterType.Name))}) ===");
            foreach (var v in m.Body.Variables) sb.AppendLine($"  .local {v.Index} {v.VariableType.Name}");
            foreach (var i in m.Body.Instructions) sb.AppendLine($"  IL_{i.Offset:X4}: {i.OpCode.Name,-12} {Fmt(i.Operand)}");
            sb.AppendLine();
        }
        foreach (var n in t.NestedTypes) Dump(n, ref types, ref methods, ft, fm, sb);
    }

    static string Fmt(object o)
    {
        if (o == null) return "";
        if (o is string s) return "\"" + s + "\"";
        if (o is Instruction ins) return $"IL_{ins.Offset:X4}";
        if (o is Instruction[] arr) return string.Join(",", arr.Select(x => $"IL_{x.Offset:X4}"));
        if (o is MethodReference mr) return mr.FullName;
        if (o is FieldReference fr) return fr.FullName;
        if (o is TypeReference tr) return tr.FullName;
        return o.ToString();
    }
}