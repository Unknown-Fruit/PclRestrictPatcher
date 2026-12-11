using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Resources;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace PclPatch
{
    /// <summary>
    /// PCL download-restriction patcher.
    /// Makes minimal IL-level edits to a PCL executable that you already own locally. No PCL files are bundled or distributed.
    /// </summary>
    internal static class Program
    {
        private const string MsgKey = "不再提供 MC 下载功能";     // fragment of the restriction message used as a marker
        private const string DummyLoaderName = "关闭下载";        // name of the dummy loader used by restricted builds
        private const string LoaderTaskType = "PCL.ModLoader/LoaderTask`2";
        private const string RealLoaderType = "PCL.ModDownload";
        private const string RealLoaderField = "DlClientListLoader";

        private static int Main(string[] args)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            int rc = Run(args);
            if (args.Length > 0 && !Console.IsInputRedirected)
            {
                Console.WriteLine();
                Console.WriteLine("Press any key to exit...");
                try { Console.ReadKey(true); } catch { }
            }
            return rc;
        }

        private static int Run(string[] args)
        {

            if (args.Length == 0 || args[0] == "-h" || args[0] == "--help")
            {
                PrintUsage();
                return args.Length == 0 ? 1 : 0;
            }

            // diagnostics: --dump <file> <method> prints IL and exception-handler regions of every method with that name
            if (args[0] == "--dump" && args.Length >= 3)
            {
                return DumpIl(args[1], args[2]);
            }

            string input = args[0];
            string output = null;
            var patches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < args.Length; i++)
            {
                if ((args[i] == "-o" || args[i] == "--output") && i + 1 < args.Length)
                {
                    output = args[++i];
                }
                else if ((args[i] == "-p" || args[i] == "--patches") && i + 1 < args.Length)
                {
                    foreach (var id in args[++i].Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        patches.Add(NormalizePatchId(id));
                    }
                }
            }
            if (output == null)
            {
                output = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(input)),
                    Path.GetFileNameWithoutExtension(input) + ".patched" + Path.GetExtension(input));
            }

            // when --patches is omitted, enable the download group
            bool doDownload = patches.Count == 0 || patches.Contains("download");
            if (patches.Count > 0 && !doDownload)
            {
                Console.WriteLine("[error] no usable patch group selected (available: download).");
                return 2;
            }

            PrintBanner();

            if (!File.Exists(input))
            {
                Console.WriteLine("[error] file not found: " + input);
                return 2;
            }
            if (string.Equals(Path.GetFullPath(input), Path.GetFullPath(output), StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("[error] the output file must differ from the input file (pass a different -o path).");
                return 2;
            }

            try
            {
                return Patch(input, output, doDownload);
            }
            catch (Exception ex)
            {
                Console.WriteLine("[error] " + ex.GetType().Name + ": " + ex.Message);
                return 3;
            }
        }

        /// <summary>Normalizes a user-supplied patch group id (common aliases accepted).</summary>
        private static string NormalizePatchId(string id)
        {
            string s = id.Trim().ToLowerInvariant();
            switch (s)
            {
                case "download":
                case "dl":
                case "d":
                    return "download";
                case "patch-disable-upd":
                case "disable-upd":
                case "no-update":
                case "noupd":
                case "upd":
                    Console.WriteLine("[warn] the patch-disable-upd group was removed in v1.5 (it blocked the update check); ignored.");
                    return "removed";
                default:
                    Console.WriteLine("[warn] unknown patch group: " + id + " (ignored; available: download)");
                    return s;
            }
        }

        private static int DumpIl(string file, string methodName)
        {
            using (var asm = AssemblyDefinition.ReadAssembly(file, new ReaderParameters { InMemory = true, ReadingMode = ReadingMode.Immediate }))
            {
                foreach (var type in asm.MainModule.Types.SelectMany(AllTypes))
                {
                    foreach (var m in type.Methods)
                    {
                        if (m.Name != methodName || !m.HasBody) continue;
                        Console.WriteLine("=== " + type.FullName + "." + m.Name + " (" + m.Parameters.Count + " params) maxstack=" + m.Body.MaxStackSize);
                        for (int vi = 0; vi < m.Body.Variables.Count; vi++)
                        {
                            Console.WriteLine("  local V_" + vi + " : " + m.Body.Variables[vi].VariableType.FullName);
                        }
                        foreach (var h in m.Body.ExceptionHandlers)
                        {
                            Console.WriteLine("  EH " + h.HandlerType + " try[" + Idx(m.Body, h.TryStart) + "," + Idx(m.Body, h.TryEnd) +
                                "] handler[" + Idx(m.Body, h.HandlerStart) + "," + Idx(m.Body, h.HandlerEnd) + "]");
                        }
                        for (int i = 0; i < m.Body.Instructions.Count; i++)
                        {
                            var ins = m.Body.Instructions[i];
                            Console.WriteLine("  " + i.ToString().PadLeft(4) + " @" + ins.Offset.ToString("X3") + ": " + ins.OpCode + " " + FormatOperand(ins, m.Body));
                        }
                    }
                }
            }
            return 0;
        }

        private static string Idx(MethodBody body, Instruction i)
        {
            return i == null ? "end" : body.Instructions.IndexOf(i).ToString();
        }

        private static string FormatOperand(Instruction i, MethodBody body)
        {
            if (i.Operand == null) return "";
            var target = i.Operand as Instruction;
            if (target != null) return "-> " + body.Instructions.IndexOf(target);
            var arr = i.Operand as Instruction[];
            if (arr != null) return "[" + string.Join(",", arr.Select(x => body.Instructions.IndexOf(x).ToString())) + "]";
            return i.Operand.ToString();
        }

        private static int Patch(string input, string output, bool doDownload)
        {
            Console.WriteLine("Input: " + Path.GetFullPath(input));
            Console.WriteLine("Patch groups: " + (doDownload ? "download" : "(none)"));

            var resolver = new EmbeddedResourceResolver();
            var reader = new ReaderParameters
            {
                InMemory = true,
                ReadSymbols = false,
                ReadingMode = ReadingMode.Immediate,
                AssemblyResolver = resolver
            };

            using (var asm = AssemblyDefinition.ReadAssembly(input, reader))
            {
                Console.WriteLine("Assembly: " + asm.Name.Name + " " + asm.Name.Version);

                if (asm.Name.Name != "Plain Craft Launcher 2")
                {
                    Console.WriteLine("[error] this is not the PCL main program (the assembly name must be Plain Craft Launcher 2).");
                    return 4;
                }

                var module = asm.MainModule;

                // PCL embeds its own dependencies (MeloongCore / PCLCS / Newtonsoft.Json ...) as resources.
                // Cecil needs to resolve those types when writing the file back, so feed it the in-memory copies.
                resolver.LoadFromModule(module);

                bool hasConst = module.Types.SelectMany(AllTypes)
                    .Where(t => t.Name == "ModSecret")
                    .SelectMany(t => t.Fields)
                    .Any(f => f.Name == "RestrictMcDownload");
                Console.WriteLine("Restriction constant RestrictMcDownload: " + (hasConst ? "present" : "not found"));
                Console.WriteLine();

                int fixedLoader = 0, fixedModpack = 0, fixedEntry = 0, fixedThrow = 0, fixedHint = 0, skippedThrow = 0;

                if (doDownload)
                {
                    fixedLoader = ReplaceDummyLoader(module);
                    fixedModpack = ModpackPatch.Apply(module, MsgKey, m => Console.WriteLine("  " + m.Trim()));
                    fixedEntry = EntryPatch.Apply(module, m => Console.WriteLine("  " + m.Trim()));
                    ScanAndPatch(module, ref fixedThrow, ref fixedHint, ref skippedThrow);
                }

                Console.WriteLine();
                Console.WriteLine("Summary: loader swapped " + fixedLoader + ", modpack install rebuilt " + fixedModpack +
                                  ", download entries restored " + fixedEntry + ", throws removed " + fixedThrow +
                                  ", hints removed " + fixedHint + ", skipped " + skippedThrow);

                if (fixedLoader == 0 && fixedModpack == 0 && fixedEntry == 0 && fixedThrow == 0 && fixedHint == 0)
                {
                    Console.WriteLine("[info] no patchable sites found: the file may already be patched, or this build has a different structure.");
                    resolver.Dispose();
                    return 5;
                }

                asm.Write(output);
                resolver.Dispose();
            }

            using (AssemblyDefinition.ReadAssembly(output, new ReaderParameters { InMemory = true, ReadingMode = ReadingMode.Immediate }))
            {
            }

            Console.WriteLine();
            Console.WriteLine("Written: " + Path.GetFullPath(output));
            Console.WriteLine("Note: close any running PCL instance before launching the patched copy.");
            return 0;
        }

        /// <summary>Replaces the IL block that builds the "download disabled" LoaderTask in LoaderInit with ldsfld DlClientListLoader.</summary>
        private static int ReplaceDummyLoader(ModuleDefinition module)
        {
            var pageType = module.GetType("PCL.PageDownloadInstall");
            var realLoaderType = module.GetType(RealLoaderType);
            var realLoaderField = realLoaderType == null
                ? null
                : realLoaderType.Fields.FirstOrDefault(f => f.Name == RealLoaderField);

            if (pageType == null || realLoaderField == null)
            {
                Console.WriteLine("  [skip] missing PCL.PageDownloadInstall or " + RealLoaderType + "." + RealLoaderField);
                return 0;
            }

            int count = 0;
            foreach (var method in pageType.Methods.Where(m => m.HasBody))
            {
                var instrs = method.Body.Instructions;
                int start = -1, end = -1;
                for (int i = 0; i < instrs.Count && start < 0; i++)
                {
                    if (instrs[i].OpCode != OpCodes.Ldstr || (instrs[i].Operand as string) != DummyLoaderName) continue;
                    for (int j = i + 1; j < instrs.Count && j <= i + 40; j++)
                    {
                        if (instrs[j].OpCode != OpCodes.Newobj) continue;
                        var mr = instrs[j].Operand as MethodReference;
                        if (mr != null && TypeNameOf(mr.DeclaringType) == LoaderTaskType)
                        {
                            start = i;
                            end = j;
                            break;
                        }
                    }
                }
                if (start < 0) continue;

                instrs[start].OpCode = OpCodes.Ldsfld;
                instrs[start].Operand = realLoaderField;
                for (int k = start + 1; k <= end; k++)
                {
                    instrs[k].OpCode = OpCodes.Nop;
                    instrs[k].Operand = null;
                }
                count++;
                Console.WriteLine("  [patched] " + pageType.FullName + "." + method.Name +
                                  ": dummy loader -> " + RealLoaderType + "." + RealLoaderField);
            }
            return count;
        }

        private static void ScanAndPatch(ModuleDefinition module, ref int fixedThrow, ref int fixedHint, ref int skippedThrow)
        {
            foreach (var type in module.Types.SelectMany(AllTypes).ToList())
            {
                foreach (var method in type.Methods.ToList())
                {
                    if (!method.HasBody) continue;
                    var body = method.Body;
                    var instrs = body.Instructions;

                    for (int i = 0; i < instrs.Count; i++)
                    {
                        if (instrs[i].OpCode != OpCodes.Ldstr) continue;
                        var s = instrs[i].Operand as string;
                        if (s == null || !s.Contains(MsgKey)) continue;

                        int kind = Classify(instrs, i);
                        if (kind == 1)
                        {
                            if (body.ExceptionHandlers.Count == 0 &&
                                method.ReturnType.MetadataType == MetadataType.Void)
                            {
                                body.Instructions.Clear();
                                body.Variables.Clear();
                                body.ExceptionHandlers.Clear();
                                body.InitLocals = false;
                                body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
                                fixedThrow++;
                                Console.WriteLine("  [patched] " + type.FullName + "." + method.Name +
                                                  ": whole body replaced with ret");
                                break;
                            }

                            skippedThrow++;
                            Console.WriteLine("  [skip] " + type.FullName + "." + method.Name +
                                              ": throw sits inside try/finally; rewriting it would yield invalid IL");
                        }
                        else if (kind == 2)
                        {
                            int end = FindHintCallEnd(instrs, i);
                            if (end <= i) continue;
                            for (int k = i; k <= end; k++)
                            {
                                instrs[k].OpCode = OpCodes.Nop;
                                instrs[k].Operand = null;
                            }
                            fixedHint++;
                            Console.WriteLine("  [patched] " + type.FullName + "." + method.Name +
                                              ": removed the download-restriction hint");
                            i = end;
                        }
                    }
                }
            }
        }

        private static int Classify(IList<Instruction> instrs, int i)
        {
            for (int j = i + 1; j < instrs.Count && j <= i + 3; j++)
            {
                if (instrs[j].OpCode != OpCodes.Newobj) continue;
                var mr = instrs[j].Operand as MethodReference;
                if (mr != null && TypeNameOf(mr.DeclaringType) == "System.Exception" &&
                    mr.Parameters.Count == 1 && j + 1 < instrs.Count && instrs[j + 1].OpCode == OpCodes.Throw)
                {
                    return 1;
                }
            }
            return FindHintCallEnd(instrs, i) > i ? 2 : 0;
        }

        private static int FindHintCallEnd(IList<Instruction> instrs, int i)
        {
            for (int j = i + 1; j < instrs.Count && j <= i + 4; j++)
            {
                var op = instrs[j].OpCode;
                if (op == OpCodes.Call || op == OpCodes.Callvirt)
                {
                    var mr = instrs[j].Operand as MethodReference;
                    return mr != null && mr.Name == "Hint" ? j : -1;
                }
                bool isLdc = op == OpCodes.Ldc_I4 || op == OpCodes.Ldc_I4_S || op == OpCodes.Ldc_I4_0 ||
                             op == OpCodes.Ldc_I4_1 || op == OpCodes.Ldc_I4_2 || op == OpCodes.Ldc_I4_3 ||
                             op == OpCodes.Ldc_I4_4 || op == OpCodes.Ldc_I4_5;
                if (!isLdc) return -1;
            }
            return -1;
        }

        private static string TypeNameOf(TypeReference tr)
        {
            var gi = tr as GenericInstanceType;
            if (gi != null) tr = gi.ElementType;
            return tr.FullName;
        }

        private static IEnumerable<TypeDefinition> AllTypes(TypeDefinition t)
        {
            yield return t;
            foreach (var n in t.NestedTypes)
            foreach (var x in AllTypes(n))
                yield return x;
        }

        private static void PrintBanner()
        {
            Console.WriteLine("==========================================================");
            Console.WriteLine(" PCL download-restriction patcher (PclRestrictPatcher) v1.6");
            Console.WriteLine("==========================================================");
            Console.WriteLine(" Purpose: patch a PCL main executable you already own, restoring Download -> Install.");
            Console.WriteLine(" Notice: this tool contains, hosts and distributes no PCL files and provides no download links.");
            Console.WriteLine("         Obtain the program legitimately; any change and its consequences are your own.");
            Console.WriteLine("==========================================================");
            Console.WriteLine();
        }

        private static void PrintUsage()
        {
            Console.WriteLine("Usage:");
            Console.WriteLine("  PclRestrictPatcher.exe <PCL-main.exe> [-o <output.exe>] [--patches <group>]");
            Console.WriteLine();
            Console.WriteLine("Patch groups (enabled by default):");
            Console.WriteLine("  download   restore the MC download page, the modpack installer and the hidden entries");
            Console.WriteLine();
            Console.WriteLine("Examples:");
            Console.WriteLine("  PclRestrictPatcher.exe \"Plain Craft Launcher 2.exe\"");
            Console.WriteLine("  PclRestrictPatcher.exe rls.exe -o \"PCL_patched.exe\"");
            Console.WriteLine();
            Console.WriteLine("Notes: the default output is <name>.patched.exe; the original file is never overwritten.");
            Console.WriteLine("       Requires .NET Framework 4.8, with Mono.Cecil.dll next to the executable.");
        }
    }

    /// <summary>
    /// Pulls the dependency assemblies out of the *.resources embedded in PCL, for Cecil to resolve.
    /// That way the tool never asks the user for any DLL and needs none of them on disk.
    /// </summary>
    internal sealed class EmbeddedResourceResolver : IAssemblyResolver
    {
        private readonly Dictionary<string, AssemblyDefinition> _cache =
            new Dictionary<string, AssemblyDefinition>(StringComparer.OrdinalIgnoreCase);

        private readonly List<AssemblyDefinition> _owned = new List<AssemblyDefinition>();

        public void LoadFromModule(ModuleDefinition module)
        {
            _cache[module.Assembly.Name.Name] = module.Assembly;

            foreach (var res in module.Resources)
            {
                var er = res as EmbeddedResource;
                if (er == null) continue;
                if (!er.Name.EndsWith(".resources", StringComparison.OrdinalIgnoreCase)) continue;

                try
                {
                    using (var s = er.GetResourceStream())
                    using (var rr = new ResourceReader(s))
                    {
                        foreach (System.Collections.DictionaryEntry e in rr)
                        {
                            var bytes = e.Value as byte[];
                            if (bytes == null || bytes.Length < 2) continue;
                            if (bytes[0] != 0x4D || bytes[1] != 0x5A) continue; // "MZ"
                            try
                            {
                                var sub = AssemblyDefinition.ReadAssembly(new MemoryStream(bytes));
                                _owned.Add(sub);
                                _cache[sub.Name.Name] = sub;
                            }
                            catch
                            {
                                // not a managed assembly: ignore
                            }
                        }
                    }
                }
                catch
                {
                    // unreadable resource: skip; a later resolve failure reports clearly
                }
            }
        }

        public AssemblyDefinition Resolve(AssemblyNameReference name)
        {
            return Resolve(name, new ReaderParameters());
        }

        public AssemblyDefinition Resolve(AssemblyNameReference name, ReaderParameters parameters)
        {
            AssemblyDefinition hit;
            if (_cache.TryGetValue(name.Name, out hit)) return hit;

            // 1) side-by-side (user put the dependency DLLs next to the tool)
            var dirPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, name.Name + ".dll");
            if (File.Exists(dirPath))
            {
                return Cache(name, dirPath);
            }

            // 2) .NET Framework runtime directory (including the WPF subfolder)
            var runtimeDir = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory();
            var runtimePath = Path.Combine(runtimeDir, name.Name + ".dll");
            if (File.Exists(runtimePath))
            {
                return Cache(name, runtimePath);
            }
            var wpfPath = Path.Combine(Path.Combine(runtimeDir, "WPF"), name.Name + ".dll");
            if (File.Exists(wpfPath))
            {
                return Cache(name, wpfPath);
            }

            // 3) let the current process find it (System / WPF and friends from the GAC)
            foreach (var id in new[] { name.FullName, name.Name })
            {
                try
                {
                    var loaded = System.Reflection.Assembly.Load(id);
                    if (!string.IsNullOrEmpty(loaded.Location) && File.Exists(loaded.Location))
                    {
                        return Cache(name, loaded.Location);
                    }
                }
                catch
                {
                }
            }

            throw new AssemblyResolutionException(name);
        }

        private AssemblyDefinition Cache(AssemblyNameReference name, string path)
        {
            var a = AssemblyDefinition.ReadAssembly(path);
            _owned.Add(a);
            _cache[name.Name] = a;
            return a;
        }

        public void Dispose()
        {
            foreach (var a in _owned) a.Dispose();
            _owned.Clear();
            _cache.Clear();
        }
    }
}
