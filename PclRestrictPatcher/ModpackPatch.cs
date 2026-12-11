using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace PclPatch
{
    /// <summary>
    /// Restriction fix for modpack installation (ModModpack.ModpackInstall).
    ///
    /// In restricted builds:
    ///   * the no-argument overload had its body replaced with a bare hint;
    ///   * the 3-argument overload throws right after detecting the pack type, and the following Select Case dispatch was deleted as unreachable.
    ///
    /// This file restores the upstream implementation:
    ///   no-arg: pick a file -> call the 3-arg overload
    ///   3-arg: PackType -> CurseForge(0) / HMCL(1) / MMC(2) / MCBBS(3) / Modrinth(4) / launcher-bundled archive(9) / anything else = plain archive
    ///
    /// Note: the 3-arg overload must leave the try block with a leave (the method has a finally that disposes the ZipArchive),
    /// and that leave must sit exactly where the original throw was: placing it on a branch target makes the CLR reject the method as invalid IL.
    /// </summary>
    internal static class ModpackPatch
    {
        private const string TypeName = "PCL.ModModpack";

        public static int Apply(ModuleDefinition module, string msgKey, Action<string> log)
        {
            var type = module.GetType(TypeName);
            if (type == null)
            {
                return 0;
            }

            int done = 0;

            var m3 = type.Methods.FirstOrDefault(m =>
                m.Name == "ModpackInstall" && m.Parameters.Count == 3 && m.HasBody);
            if (m3 != null && ContainsMessage(m3.Body, msgKey) && RebuildDispatch(m3, log))
            {
                done++;
            }

            var m0 = type.Methods.FirstOrDefault(m =>
                m.Name == "ModpackInstall" && m.Parameters.Count == 0 && m.HasBody);
            if (m0 != null && ContainsMessage(m0.Body, msgKey) && RebuildNoArg(module, m0, log))
            {
                done++;
            }

            return done;
        }

        private static bool ContainsMessage(MethodBody body, string msgKey)
        {
            return body.Instructions.Any(i =>
                i.OpCode == OpCodes.Ldstr && (i.Operand as string) != null &&
                ((string)i.Operand).Contains(msgKey));
        }

        // ---------------- 3-arg overload: rebuild the Select Case dispatch ----------------

        private static bool RebuildDispatch(MethodDefinition method, Action<string> log)
        {
            var body = method.Body;
            var ins = body.Instructions;
            var il = body.GetILProcessor();

            int site = -1;
            for (int i = 0; i + 2 < ins.Count; i++)
            {
                if (ins[i].OpCode == OpCodes.Ldstr && ((ins[i].Operand as string) ?? "").Contains("不再提供") &&
                    ins[i + 1].OpCode == OpCodes.Newobj && ins[i + 2].OpCode == OpCodes.Throw)
                {
                    site = i;
                    break;
                }
            }
            if (site < 0)
            {
                return false;
            }

            var resultLocal = FindLocal(body, "PCL.ModLoader/LoaderCombo`1<System.String>");
            var archiveLocal = FindLocal(body, "System.IO.Compression.ZipArchive");
            var packTypeLocal = FindInt32Local(body);
            var baseFolderLocal = FindEmptyStringLocal(body);

            if (resultLocal == null || archiveLocal == null || packTypeLocal == null || baseFolderLocal == null)
            {
                log("[skip] ModpackInstall(File, InstanceName, Logo): required locals not found, unexpected shape");
                return false;
            }

            var t = method.DeclaringType;
            var mCurseForge = Find(t, "InstallPackCurseForge", 5);
            var mHmcl = Find(t, "InstallPackHMCL", 3);
            var mMmc = Find(t, "InstallPackMMC", 3);
            var mMcbbs = Find(t, "InstallPackMCBBS", 4);
            var mModrinth = Find(t, "InstallPackModrinth", 5);
            var mLauncherPack = Find(t, "InstallPackLauncherPack", 3);
            var mCompress = Find(t, "InstallPackCompress", 2);

            if (mCurseForge == null || mHmcl == null || mMmc == null || mMcbbs == null ||
                mModrinth == null || mLauncherPack == null || mCompress == null)
            {
                log("[skip] ModpackInstall(File, InstanceName, Logo): InstallPack* methods missing, unexpected shape");
                return false;
            }

            // exit block (end of the method, outside every exception handler)
            var exitLoad = Instruction.Create(OpCodes.Ldloc, resultLocal);
            var openTryEnd = body.ExceptionHandlers.Where(h => h.TryEnd == null).ToList();
            var openHandlerEnd = body.ExceptionHandlers.Where(h => h.HandlerEnd == null).ToList();

            // the final leave: placed exactly where the original throw was
            var leaveInstr = ins[site + 2];
            var newObjInstr = ins[site + 1];

            // every case body ends with a br to leaveInstr
            var lists = new SortedDictionary<int, List<Instruction>>
            {
                { 0, CaseBody(mCurseForge, true, true, resultLocal, archiveLocal, baseFolderLocal, leaveInstr) },
                { 1, CaseBody(mHmcl, false, false, resultLocal, archiveLocal, baseFolderLocal, leaveInstr) },
                { 2, CaseBody(mMmc, false, false, resultLocal, archiveLocal, baseFolderLocal, leaveInstr) },
                { 3, CaseBody(mMcbbs, true, false, resultLocal, archiveLocal, baseFolderLocal, leaveInstr) },
                { 4, CaseBody(mModrinth, true, true, resultLocal, archiveLocal, baseFolderLocal, leaveInstr) },
                { 9, CaseBody(mLauncherPack, false, false, resultLocal, archiveLocal, baseFolderLocal, leaveInstr) }
            };
            var defBody = CaseBody(mCompress, false, false, resultLocal, archiveLocal, baseFolderLocal, leaveInstr);
            var defLabel = defBody[0];

            // in-place rewrite: ldstr -> ldloc PackType, then insert the chain and the case bodies
            var siteInstr = ins[site];
            siteInstr.OpCode = OpCodes.Ldloc;
            siteInstr.Operand = packTypeLocal;

            // use an if-chain instead of switch (more robust across implementations)
            var prelude = new List<Instruction>();
            foreach (var kv in lists)
            {
                prelude.Add(Instruction.Create(OpCodes.Ldloc, packTypeLocal));
                prelude.Add(Instruction.Create(OpCodes.Ldc_I4, kv.Key));
                prelude.Add(Instruction.Create(OpCodes.Beq, kv.Value[0]));
            }

            var anchor = siteInstr;
            foreach (var i in prelude)
            {
                il.InsertAfter(anchor, i);
                anchor = i;
            }
            foreach (var i in defBody)
            {
                il.InsertAfter(anchor, i);
                anchor = i;
            }
            foreach (var kv in lists)
            {
                foreach (var i in kv.Value)
                {
                    il.InsertAfter(anchor, i);
                    anchor = i;
                }
            }

            // drop the now-useless newobj; turn the throw into a leave (leaves the try, runs the finally)
            newObjInstr.OpCode = OpCodes.Nop;
            newObjInstr.Operand = null;
            leaveInstr.OpCode = OpCodes.Leave;
            leaveInstr.Operand = exitLoad;

            // compute the required stack depth (case 0 pushes up to 5 args) so maxstack is sufficient
            if (body.MaxStackSize < 6) body.MaxStackSize = 6;

            // append the exit block and fix the open boundary
            il.Append(exitLoad);
            il.Append(Instruction.Create(OpCodes.Ret));
            foreach (var h in openTryEnd) h.TryEnd = exitLoad;
            foreach (var h in openHandlerEnd) h.HandlerEnd = exitLoad;

            Console.WriteLine("  [patched] ModModpack.ModpackInstall(File, InstanceName, Logo): pack-type dispatch restored " +
                              "(CurseForge/HMCL/MMC/MCBBS/Modrinth/launcher archive/plain archive)");
            return true;
        }

        private static List<Instruction> CaseBody(
            MethodReference target, bool needName, bool needLogo,
            VariableDefinition result, VariableDefinition archive, VariableDefinition baseFolder,
            Instruction leave)
        {
            // push as many args as the target declares: File, Archive, ArchiveBaseFolder, InstanceName, Logo
            int want = target.Parameters.Count;
            var list = new List<Instruction> { Instruction.Create(OpCodes.Ldarg_0) };
            if (want >= 2) list.Add(Instruction.Create(OpCodes.Ldloc, archive));
            if (want >= 3) list.Add(Instruction.Create(OpCodes.Ldloc, baseFolder));
            if (want >= 4) list.Add(Instruction.Create(OpCodes.Ldarg_1));
            if (want >= 5) list.Add(Instruction.Create(OpCodes.Ldarg_2));
            list.Add(Instruction.Create(OpCodes.Call, target));
            list.Add(Instruction.Create(OpCodes.Stloc, result));
            list.Add(Instruction.Create(OpCodes.Br, leave));
            return list;
        }

        // ---------------- no-arg overload: restore "pick a file -> install" ----------------

        private static bool RebuildNoArg(ModuleDefinition module, MethodDefinition method, Action<string> log)
        {
            var selectFile = FindMethodRef(module, "Dialogs", "SelectFile", 4);
            var firstOrDefault = FindMethodRef(module, "Enumerable", "FirstOrDefault", 1);
            var isNullOrEmpty = FindMethodRef(module, "String", "IsNullOrEmpty", 1);
            var m3 = method.DeclaringType.Methods.FirstOrDefault(m =>
                m.Name == "ModpackInstall" && m.Parameters.Count == 3);

            if (selectFile == null || firstOrDefault == null || isNullOrEmpty == null || m3 == null)
            {
                log("[skip] ModpackInstall(): SelectFile / FirstOrDefault references not found");
                return false;
            }

            var body = method.Body;
            var il = body.GetILProcessor();
            var fileLocal = new VariableDefinition(module.TypeSystem.String);
            body.Variables.Add(fileLocal);

            body.Instructions.Clear();
            body.ExceptionHandlers.Clear();

            var afterCheck = Instruction.Create(OpCodes.Ldloc, fileLocal);
            il.Append(Instruction.Create(OpCodes.Ldstr, "选择整合包压缩文件"));
            il.Append(Instruction.Create(OpCodes.Ldc_I4_0));
            il.Append(Instruction.Create(OpCodes.Ldnull));
            il.Append(Instruction.Create(OpCodes.Ldnull));
            il.Append(Instruction.Create(OpCodes.Call, selectFile));
            il.Append(Instruction.Create(OpCodes.Call, firstOrDefault));
            il.Append(Instruction.Create(OpCodes.Stloc, fileLocal));
            il.Append(Instruction.Create(OpCodes.Ldloc, fileLocal));
            il.Append(Instruction.Create(OpCodes.Call, isNullOrEmpty));
            il.Append(Instruction.Create(OpCodes.Brfalse, afterCheck));
            il.Append(Instruction.Create(OpCodes.Ret));
            il.Append(afterCheck);
            il.Append(Instruction.Create(OpCodes.Ldnull));
            il.Append(Instruction.Create(OpCodes.Ldnull));
            il.Append(Instruction.Create(OpCodes.Call, m3));
            il.Append(Instruction.Create(OpCodes.Pop));
            il.Append(Instruction.Create(OpCodes.Ret));

            Console.WriteLine("  [patched] ModModpack.ModpackInstall(): choose-file -> install restored");
            return true;
        }

        // ---------------- helpers ----------------

        private static MethodDefinition Find(TypeDefinition type, string name, int paramCount)
        {
            return type.Methods.FirstOrDefault(m => m.Name == name && m.Parameters.Count == paramCount);
        }

        private static VariableDefinition FindLocal(MethodBody body, string typeFullName)
        {
            foreach (var v in body.Variables)
            {
                var t = v.VariableType;
                var gi = t as GenericInstanceType;
                if (gi != null && gi.FullName == typeFullName) return v;
                if (t.FullName == typeFullName) return v;
            }
            return null;
        }

        private static VariableDefinition FindInt32Local(MethodBody body)
        {
            return body.Variables.FirstOrDefault(v => v.VariableType.MetadataType == MetadataType.Int32);
        }

        private static VariableDefinition FindEmptyStringLocal(MethodBody body)
        {
            var ins = body.Instructions;
            for (int i = 0; i + 1 < ins.Count; i++)
            {
                if (ins[i].OpCode != OpCodes.Ldstr || ((string)ins[i].Operand) != "") continue;
                var next = ins[i + 1];
                var v = next.Operand as VariableDefinition;
                if (v != null) return v;
                int idx = next.OpCode == OpCodes.Stloc_0 ? 0 : next.OpCode == OpCodes.Stloc_1 ? 1 :
                          next.OpCode == OpCodes.Stloc_2 ? 2 : next.OpCode == OpCodes.Stloc_3 ? 3 : -1;
                if (idx >= 0 && idx < body.Variables.Count) return body.Variables[idx];
            }
            return null;
        }

        /// <summary>Borrows a method reference from an existing call site so generic signatures need not be hand-built.</summary>
        private static MethodReference FindMethodRef(ModuleDefinition module, string typeNamePart, string methodName, int paramCount)
        {
            foreach (var type in module.Types.SelectMany(AllTypes))
            {
                foreach (var m in type.Methods)
                {
                    if (!m.HasBody) continue;
                    foreach (var i in m.Body.Instructions)
                    {
                        if (i.OpCode != OpCodes.Call && i.OpCode != OpCodes.Callvirt) continue;
                        var mr = i.Operand as MethodReference;
                        if (mr == null || mr.Name != methodName || mr.Parameters.Count != paramCount) continue;
                        var dt = mr.DeclaringType;
                        var gi = dt as GenericInstanceType;
                        if (gi != null) dt = gi.ElementType;
                        if (dt.Name == typeNamePart || dt.FullName.EndsWith("." + typeNamePart))
                        {
                            return module.ImportReference(mr);
                        }
                    }
                }
            }
            return null;
        }

        private static IEnumerable<TypeDefinition> AllTypes(TypeDefinition t)
        {
            yield return t;
            foreach (var n in t.NestedTypes)
            foreach (var x in AllTypes(n))
                yield return x;
        }
    }
}
