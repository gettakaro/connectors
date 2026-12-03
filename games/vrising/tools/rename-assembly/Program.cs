// The V Rising server already loads an assembly named Newtonsoft.Json (the interop stub of the game's own IL2CPP copy),
// so the plugin's Newtonsoft.Json would never load. This gives our copy its own identity and points the plugin at it:
//   rename-assembly <bin dir> <plugin dll name> <dependency name> <new name>
using System; using System.IO; using System.Linq; using Mono.Cecil;
string dir = args[0], plugin = args[1], dep = args[2], renamed = args[3];
string depPath = Path.Combine(dir, dep + ".dll"), outPath = Path.Combine(dir, renamed + ".dll"), pluginPath = Path.Combine(dir, plugin + ".dll");
using (var a = AssemblyDefinition.ReadAssembly(depPath))
{
    a.Name.Name = renamed; a.Name.PublicKey = Array.Empty<byte>(); a.Name.PublicKeyToken = Array.Empty<byte>(); a.Name.HasPublicKey = false;
    a.MainModule.Name = renamed + ".dll"; a.MainModule.Attributes &= ~ModuleAttributes.StrongNameSigned;
    a.Write(outPath);
}
File.Delete(depPath);
var p = AssemblyDefinition.ReadAssembly(new MemoryStream(File.ReadAllBytes(pluginPath)));
var r = p.MainModule.AssemblyReferences.FirstOrDefault(x => x.Name == dep) ?? throw new Exception(plugin + " does not reference " + dep);
r.Name = renamed; r.PublicKeyToken = Array.Empty<byte>();
p.Write(pluginPath);
Console.WriteLine("renamed " + dep + " -> " + renamed + " and patched " + plugin);
