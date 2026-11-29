// Lists every call from a mod DLL into the game's .NET libraries (mscorlib, System, System.Core…) that
// lands on a method the game's build stripped: it exists but has no body, so calling it throws
// "BadImageFormatException: Method has zero rva" at runtime. Also lists methods missing outright.
// Checks against what the game really loads: MelonLoader's patched mscorlib/System first, then the
// game's Managed folder.
// Run with check-stripped.sh. Not part of TinyMultiplayer.csproj.
using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

public static class StripCheck
{
  public static int Main(string[] args)
  {
    // args[0]: folders to load framework DLLs from, first match wins, separated by '|'.
    var resolver = new GameResolver(args[0].Split('|'));
    int problems = 0;

    foreach (string dll in args.Skip(1))
    {
      var module = ModuleDefinition.ReadModule(dll, new ReaderParameters { AssemblyResolver = resolver });
      foreach (var type in module.GetTypes())
      foreach (var method in type.Methods.Where(m => m.HasBody))
      foreach (var ins in method.Body.Instructions)
      {
        var target = ins.Operand as MethodReference;
        // Arrays' Get/Set/ctor are made by the runtime, not stored in a library.
        if (target == null || target.DeclaringType is ArrayType || !IsFramework(target.DeclaringType.Scope.Name)) continue;
        MethodDefinition def;
        try { def = target.Resolve(); } catch { def = null; }
        string where = $"{Path.GetFileName(dll)}: {type.FullName}.{method.Name}";
        if (def == null) { Console.WriteLine($"MISSING   {target.FullName}\n          from {where}"); problems++; }
        else
        {
          // Follow the call into the framework too: a body-less method a few calls down fails the same way.
          var path = FindStripped(def, 0, new System.Collections.Generic.HashSet<MethodDefinition>());
          if (path != null) { Console.WriteLine($"STRIPPED  {path}\n          from {where}"); problems++; }
        }
      }
    }
    Console.WriteLine(problems == 0 ? "No stripped or missing framework methods used." : $"{problems} call(s) to stripped or missing methods.");
    return problems == 0 ? 0 : 1;
  }

  private const int MaxDepth = 6;

  // "A -> B -> C" down to the first stripped method reached through direct calls, or null.
  private static string FindStripped(MethodDefinition m, int depth, System.Collections.Generic.HashSet<MethodDefinition> seen)
  {
    if (!seen.Add(m)) return null;
    if (IsStripped(m)) return m.DeclaringType.Name + "." + m.Name;
    if (depth >= MaxDepth || !m.HasBody) return null;
    // Types the body uses (locals, and types/fields it names) must exist too: Unity strips whole
    // types the game never touches (GUI.DrawTexture's Internal_DrawTextureArguments, 2026-11-24).
    foreach (var v in m.Body.Variables)
      if (!Resolves(v.VariableType)) return m.DeclaringType.Name + "." + m.Name + " uses missing type " + v.VariableType.FullName;
    foreach (var ins in m.Body.Instructions)
    {
      var tr = ins.Operand as TypeReference ?? (ins.Operand as FieldReference)?.DeclaringType ?? (ins.Operand as MethodReference)?.DeclaringType;
      if (tr != null && !Resolves(tr)) return m.DeclaringType.Name + "." + m.Name + " uses missing type " + tr.FullName;
    }
    foreach (var ins in m.Body.Instructions)
    {
      // Only plain calls and constructors: virtual calls could go anywhere.
      if ((ins.OpCode.Code != Code.Call && ins.OpCode.Code != Code.Newobj) || !(ins.Operand is MethodReference r) || r.DeclaringType is ArrayType) continue;
      MethodDefinition d;
      try { d = r.Resolve(); } catch { continue; }
      if (d == null) continue;
      var rest = FindStripped(d, depth + 1, seen);
      if (rest != null) return m.DeclaringType.Name + "." + m.Name + " -> " + rest;
    }
    return null;
  }

  private static bool Resolves(TypeReference t)
  {
    while (t is TypeSpecification spec) t = spec.ElementType; // arrays, byref, generic instances
    if (t is GenericParameter) return true;
    try { return t.Resolve() != null; } catch { return false; }
  }

  private static bool IsStripped(MethodDefinition d) =>
    d.RVA == 0 && !d.IsAbstract && !d.IsPInvokeImpl && !d.IsRuntime && !d.IsInternalCall && !d.DeclaringType.IsInterface;

  // DefaultAssemblyResolver quietly takes mscorlib and GAC assemblies from the Mono running this
  // tool; this only ever loads the game's own copies.
  private sealed class GameResolver : IAssemblyResolver
  {
    private readonly string[] _dirs;
    private readonly System.Collections.Generic.Dictionary<string, AssemblyDefinition> _cache = new System.Collections.Generic.Dictionary<string, AssemblyDefinition>();
    public GameResolver(string[] dirs) { _dirs = dirs; }
    public AssemblyDefinition Resolve(AssemblyNameReference name) => Resolve(name, new ReaderParameters());
    public AssemblyDefinition Resolve(AssemblyNameReference name, ReaderParameters parameters)
    {
      AssemblyDefinition a;
      if (_cache.TryGetValue(name.Name, out a)) return a;
      string path = _dirs.Select(d => Path.Combine(d, name.Name + ".dll")).FirstOrDefault(File.Exists);
      if (path == null) throw new AssemblyResolutionException(name);
      a = AssemblyDefinition.ReadAssembly(path, new ReaderParameters { AssemblyResolver = this });
      _cache[name.Name] = a;
      return a;
    }
    public void Dispose() { }
  }

  private static bool IsFramework(string scope) =>
    scope == "mscorlib" || scope == "netstandard" || scope.StartsWith("System") || scope.StartsWith("UnityEngine") || scope.StartsWith("MessagePack") || scope.StartsWith("Unity.");
}
