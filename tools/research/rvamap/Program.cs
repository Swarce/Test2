// Writes "RVA<TAB>Assembly<TAB>Type::Method(params)" for every method carrying Cpp2IL's AddressAttribute.
// usage: rvamap <cpp2il dll folder> <output.tsv>
using AsmResolver.DotNet;

var dir = args[0];
using var w = new StreamWriter(args[1]);
foreach (var f in Directory.GetFiles(dir, "*.dll").Order(StringComparer.Ordinal))
{
    ModuleDefinition m;
    try { m = ModuleDefinition.FromFile(f); }
    catch (BadImageFormatException) { continue; }
    foreach (var t in m.GetAllTypes())
        foreach (var md in t.Methods)
        {
            var a = md.CustomAttributes.FirstOrDefault(c => c.Constructor?.DeclaringType?.Name == "AddressAttribute");
            if (a?.Signature == null) continue;
            var rva = a.Signature.NamedArguments.FirstOrDefault(n => n.MemberName == "RVA")?.Argument.Element?.ToString() ?? "?";
            var ps = string.Join(",", md.Parameters.Select(p => p.ParameterType.Name));
            w.WriteLine($"{rva}\t{Path.GetFileNameWithoutExtension(f)}\t{t.FullName}::{md.Name}({ps})");
        }
}
