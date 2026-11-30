using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;

class P
{
    static readonly string[] Kw = { "Photon","MasterServer","GameServer","LoadBalancing","NetView","NetConn","Network",
        "Peer","Lobby","Room","Matchmak","Server","Connect","Replication","Sync","Session","P2P","Realtime","Transport" };

    static void Main(string[] a)
    {
        string path = a.Length > 0 ? a[0] : @"E:\yl\steam\steamapps\common\The Escapists 2\TheEscapists2_Data\Managed\Assembly-CSharp.dll";
        string outPath = a.Length > 1 ? a[1] : Path.Combine(AppContext.BaseDirectory, "metadata_dump.txt");

        using var fs = File.OpenRead(path);
        using var pe = new PEReader(fs);
        var md = pe.GetMetadataReader();
        var sb = new StringBuilder();

        int types = 0, hits = 0;
        foreach (var th in md.TypeDefinitions)
        {
            var td = md.GetTypeDefinition(th);
            string ns = md.GetString(td.Namespace);
            string nm = md.GetString(td.Name);
            string full = string.IsNullOrEmpty(ns) ? nm : ns + "." + nm;
            types++;
            bool allMode = a.Length > 2 && a[2] == "--all";
            if (!allMode && !Kw.Any(k => full.Contains(k, StringComparison.OrdinalIgnoreCase))) continue;
            hits++;

            sb.AppendLine("TYPE " + full + (td.BaseType.IsNil ? "" : "  : " + TypeName(md, td.BaseType)));

            int mn = 0;
            foreach (var mh in td.GetMethods())
            {
                var m = md.GetMethodDefinition(mh);
                string name = md.GetString(m.Name);
                mn++;
                if (mn > 400) break;
                if (!(name.Contains("Connect") || name.Contains("RPC") || name.Contains("Send")
                      || name.Contains("Lobby") || name.Contains("Room") || name.Contains("Join")
                      || name.Contains("Peer") || name.Contains("Server"))) continue;

                var vis = (m.Attributes & System.Reflection.MethodAttributes.MemberAccessMask) switch
                {
                    System.Reflection.MethodAttributes.Public => "public",
                    System.Reflection.MethodAttributes.Private => "private",
                    System.Reflection.MethodAttributes.Assembly => "internal",
                    System.Reflection.MethodAttributes.Family => "protected",
                    _ => "other"
                };
                var stat = (m.Attributes & System.Reflection.MethodAttributes.Static) != 0 ? "static " : "";
                sb.AppendLine("    " + vis + " " + stat + name + "(" + Params(md, m) + ")");
            }

            foreach (var fh in td.GetFields())
            {
                var f = md.GetFieldDefinition(fh);
                sb.AppendLine("    field " + md.GetString(f.Name) + " : " + f.DecodeSignature(new Prov(), null));
            }
            sb.AppendLine();
        }

        sb.Insert(0, "total types=" + types + "  matched=" + hits + "\n\n");
        File.WriteAllText(outPath, sb.ToString(), Encoding.UTF8);
        Console.WriteLine("wrote " + outPath + "  (types=" + types + ", matched=" + hits + ")");
    }

    static string Params(MetadataReader md, MethodDefinition m)
    {
        var sig = m.DecodeSignature(new Prov(), null);
        var parts = new List<string>();
        int i = 0;
        foreach (var ph in m.GetParameters())
        {
            var p = md.GetParameter(ph);
            if (p.SequenceNumber == 0) continue;
            string t = (i < sig.ParameterTypes.Length) ? sig.ParameterTypes[i] : "?";
            parts.Add(md.GetString(p.Name) + ":" + t);
            i++;
        }
        return string.Join(", ", parts);
    }
    static string TypeName(MetadataReader md, EntityHandle h) { return TypeName(md, h, new Prov()); }
    static string TypeName(MetadataReader md, EntityHandle h, Prov prov)
    {
        if (h.IsNil) return "void";
        try
        {
            switch (h.Kind)
            {
                case HandleKind.TypeDefinition:
                    {
                        var td = md.GetTypeDefinition((TypeDefinitionHandle)h);
                        string ns = md.GetString(td.Namespace);
                        string n = md.GetString(td.Name);
                        return string.IsNullOrEmpty(ns) ? n : ns + "." + n;
                    }
                case HandleKind.TypeReference:
                    {
                        var tr = md.GetTypeReference((TypeReferenceHandle)h);
                        string ns = md.GetString(tr.Namespace);
                        string n = md.GetString(tr.Name);
                        return string.IsNullOrEmpty(ns) ? n : ns + "." + n;
                    }
                case HandleKind.TypeSpecification:
                    {
                        var ts = md.GetTypeSpecification((TypeSpecificationHandle)h);
                        return ts.DecodeSignature(prov, null);
                    }
            }
        }
        catch { }
        return "?";
    }
}

class Prov : ISignatureTypeProvider<string, object>
{
    public string GetPrimitiveType(PrimitiveTypeCode c) => c.ToString();
    public string GetTypeFromDefinition(MetadataReader r, TypeDefinitionHandle h, byte k) => "def:" + r.GetString(r.GetTypeDefinition(h).Name);
    public string GetTypeFromReference(MetadataReader r, TypeReferenceHandle h, byte k)
    {
        var tr = r.GetTypeReference(h);
        string ns = r.GetString(tr.Namespace); string n = r.GetString(tr.Name);
        return string.IsNullOrEmpty(ns) ? n : ns + "." + n;
    }
    public string GetTypeFromSpecification(MetadataReader r, object g, TypeSpecificationHandle h, byte k)
        => r.GetTypeSpecification(h).DecodeSignature(this, g);
    public string GetSZArrayType(string e) => e + "[]";
    public string GetArrayType(string e, ArrayShape s) => e + "[,]";
    public string GetByReferenceType(string e) => "ref " + e;
    public string GetPointerType(string e) => e + "*";
    public string GetGenericInstantiation(string g, System.Collections.Immutable.ImmutableArray<string> a) => g + "<" + string.Join(",", a) + ">";
    public string GetGenericMethodParameter(object g, int i) => "!!" + i;
    public string GetGenericTypeParameter(object g, int i) => "!" + i;
    public string GetFunctionPointerType(MethodSignature<string> s) => "fnptr";
    public string GetModifiedType(string m, string u, bool r) => u;
    public string GetPinnedType(string e) => e;
}

