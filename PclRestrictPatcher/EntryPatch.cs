using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace PclPatch
{
    /// <summary>
    /// Undoes the "download entries hidden" change introduced in PCL 2.99.0.1.
    ///
    /// The 2.99.0.1 release notes say "removed: MC download entries", which maps to three edits:
    ///   1. PageDownloadLeft ctor: collapses the "vanilla game" item and the "community resources" heading,
    ///      and forces the default page to "Mod", which hides the install entry entirely;
    ///   2. PageResource.PageType setter: the "install modpack" button used to show only for the modpack type,
    ///      now it is hard-coded to Collapsed;
    ///   3. PageSelectRight: the "download game" button on the empty page used to follow a setting; now it is hard-coded to Collapsed.
    ///
    /// This file restores all three to their 2.99.0.0 behaviour. On older builds none of the markers exist, so each step is skipped.
    /// </summary>
    internal static class EntryPatch
    {
        public static int Apply(ModuleDefinition module, Action<string> log)
        {
            int done = 0;
            if (RestoreDownloadLeftItems(module, log)) done++;
            if (RestoreInstallModpackButton(module, log)) done++;
            if (RestoreEmptyDownloadButton(module, log)) done++;
            return done;
        }

        // ---- 1) PageDownloadLeft..ctor: drop the Collapsed calls and the forced default page ----
        private static bool RestoreDownloadLeftItems(ModuleDefinition module, Action<string> log)
        {
            var type = module.GetType("PCL.PageDownloadLeft");
            var ctor = type == null ? null : type.Methods.FirstOrDefault(m => m.Name == ".ctor" && m.Parameters.Count == 0 && m.HasBody);
            if (ctor == null)
            {
                return false;
            }

            var body = ctor.Body;
            var ins = body.Instructions;

            int init = -1;
            for (int i = 0; i < ins.Count; i++)
            {
                var mr = ins[i].Operand as MethodReference;
                if (ins[i].OpCode == OpCodes.Call && mr != null && mr.Name == "InitializeComponent" &&
                    mr.DeclaringType.FullName == type.FullName)
                {
                    init = i;
                    break;
                }
            }
            if (init < 0 || init + 1 >= ins.Count)
            {
                return false;
            }

            // tail of the ctor: everything between InitializeComponent and ret
            var tail = ins.Skip(init + 1).ToList();
            int retIdx = tail.FindIndex(x => x.OpCode == OpCodes.Ret);
            if (retIdx <= 0)
            {
                return false;
            }
            var removed = tail.Take(retIdx).ToList();

            bool looksLikeHiding = removed.Any(x =>
                (x.OpCode == OpCodes.Callvirt || x.OpCode == OpCodes.Call) &&
                (x.Operand as MethodReference) != null &&
                ((MethodReference)x.Operand).Name == "set_Visibility");

            if (!looksLikeHiding)
            {
                return false;
            }

            var il = body.GetILProcessor();
            foreach (var x in removed)
            {
                il.Remove(x);
            }

            Console.WriteLine("  [patched] PCL.PageDownloadLeft..ctor: vanilla-game item and community-resources heading restored, default page back to Default");
            return true;
        }

        // ---- 2) PageResource.set_PageType: show "install modpack" for the modpack type only ----
        private static bool RestoreInstallModpackButton(ModuleDefinition module, Action<string> log)
        {
            var type = module.GetType("PCL.PageResource");
            var setter = type == null ? null : type.Methods.FirstOrDefault(m => m.Name == "set_PageType" && m.HasBody);
            if (setter == null)
            {
                return false;
            }

            var body = setter.Body;
            var ins = body.Instructions;

            int getter = -1;
            for (int i = 0; i < ins.Count; i++)
            {
                var mr = ins[i].Operand as MethodReference;
                if (mr != null && mr.Name == "get_BtnSearchInstallModPack")
                {
                    getter = i;
                    break;
                }
            }
            if (getter < 0)
            {
                return false;
            }

            // after the getter we expect ... ldc.i4.2 ... callvirt set_Visibility
            int setVis = -1;
            for (int i = getter + 1; i < ins.Count && i < getter + 10; i++)
            {
                var mr = ins[i].Operand as MethodReference;
                if (mr != null && mr.Name == "set_Visibility")
                {
                    setVis = i;
                    break;
                }
            }
            if (setVis < 0)
            {
                return false;
            }

            // only handle the hard-coded Collapsed form used by 2.99.0.1:
            // between the getter and set_Visibility there may only be constant-loading instructions, no branches
            // (2.99.0.0 uses the conditional form value == ModPack ? Visible : Collapsed with beq/br, so it must be skipped)
            var between = new List<Instruction>();
            for (int i = getter + 1; i < setVis; i++) between.Add(ins[i]);
            if (between.Any(x => x.OpCode.FlowControl == FlowControl.Branch ||
                                 x.OpCode.FlowControl == FlowControl.Cond_Branch ||
                                 x.OpCode.FlowControl == FlowControl.Call))
            {
                return false;
            }
            if (!between.Any(x => x.OpCode == OpCodes.Ldc_I4_2))
            {
                return false;
            }

            var setVisInstr = ins[setVis];
            var il = body.GetILProcessor();

            // remove everything between getter and set_Visibility (the only pending stack value is the Button, keep it)
            foreach (var x in between) il.Remove(x);

            // insert after the getter: value == 2 ? Visible : Collapsed
            var visible = Instruction.Create(OpCodes.Ldc_I4_0); // Visibility.Visible
            var seq = new[]
            {
                Instruction.Create(OpCodes.Ldarg_1),
                Instruction.Create(OpCodes.Ldc_I4_2),
                Instruction.Create(OpCodes.Ceq),
                Instruction.Create(OpCodes.Brtrue, visible),
                Instruction.Create(OpCodes.Ldc_I4_2),          // Collapsed
                Instruction.Create(OpCodes.Br, setVisInstr),
                visible
            };

            var anchor = ins[getter];
            foreach (var i in seq)
            {
                il.InsertAfter(anchor, i);
                anchor = i;
            }

            Console.WriteLine("  [patched] PCL.PageResource.set_PageType: install-modpack button restored for the modpack type");
            return true;
        }

        // ---- 3) PageSelectRight: restore the download-game button on the empty page ----
        private static bool RestoreEmptyDownloadButton(ModuleDefinition module, Action<string> log)
        {
            var type = module.GetType("PCL.PageSelectRight");
            if (type == null)
            {
                return false;
            }

            foreach (var method in type.Methods.Where(m => m.HasBody))
            {
                var ins = method.Body.Instructions;
                for (int i = 0; i < ins.Count; i++)
                {
                    if (ins[i].OpCode != OpCodes.Ldstr) continue;
                    var s = ins[i].Operand as string;
                    if (s == null || !s.Contains("未找到任何版本的游戏")) continue;

                    // look ahead for get_BtnEmptyDownload -> ldc.i4.2 -> set_Visibility
                    int getter = -1;
                    for (int k = i + 1; k < ins.Count && k <= i + 16; k++)
                    {
                        var mr = ins[k].Operand as MethodReference;
                        if (mr != null && mr.Name == "get_BtnEmptyDownload") { getter = k; break; }
                    }
                    if (getter < 0) continue;

                    for (int k = getter + 1; k < ins.Count && k <= getter + 4; k++)
                    {
                        var mr = ins[k].Operand as MethodReference;
                        if (mr != null && mr.Name == "set_Visibility") break;
                        // only accept the hard-coded form where ldc.i4.2 follows the getter; on 2.99.0.0 this is a full conditional,
                        // with a Settings.Get call and branches, so bail out instead of corrupting older builds
                        if (ins[k].OpCode.FlowControl == FlowControl.Branch ||
                            ins[k].OpCode.FlowControl == FlowControl.Cond_Branch ||
                            ins[k].OpCode.FlowControl == FlowControl.Call)
                        {
                            break;
                        }
                        if (ins[k].OpCode == OpCodes.Ldc_I4_2)
                        {
                            ins[k].OpCode = OpCodes.Ldc_I4_0; // Collapsed -> Visible
                            Console.WriteLine("  [patched] PCL.PageSelectRight: " + method.Name +
                                              ": download-game button on the empty page restored to Visible");
                            return true;
                        }
                    }
                }
            }
            return false;
        }
    }
}
