using HarmonyLib;
using System.Collections.Generic;
using System.Reflection.Emit;
using UnityEngine;

namespace TrickyMaddnessLevelHook
{
    public partial class Plugin
    {
        // TM 27171580 Snowboarder.Simulate, every rider step (IL-read):
        //   for (i = 0; i < respawnPointsParent.childCount; i++) {
        //       var p = respawnPointsParent.GetChild(i);
        //       var d = transform.position - p.position;
        //       if (d.sqrMagnitude < 900 && Dot(d, p.forward) > 0) { passedPoints.Remove(i); passedPoints.Add(i); }
        //   }
        // ~5 engine calls per marker. A peak has a few hundred markers; the On Tour Big
        // Race chain has ~2,400, and at ~13 rider steps a frame that loop alone cost
        // ~700 us per step (profiled: Simulate 964 us/call on Big Race vs 259 on HAWAII,
        // with every patched child call accounting for under 50 us of the gap).
        // The transpiler below swaps the loop for one call here, which runs the same test
        // in the same order over a cached array. Custom maps only: built-in levels take
        // the original Transform walk, so they stay stock.
        static readonly System.Reflection.FieldInfo fSbRespawnParent = AccessTools.Field(typeof(Snowboarder), "respawnPointsParent");
        static readonly System.Reflection.FieldInfo fSbPassedPoints = AccessTools.Field(typeof(Snowboarder), "passedPoints");

        internal static bool HasRespawnScanLoop { get { return fSbPassedPoints != null; } }

        static Transform _rsParent;
        static int _rsCount = -1;
        static Vector3[] _rsPos = new Vector3[0];
        static Vector3[] _rsFwd = new Vector3[0];

        public static void ScanRespawnPoints(Snowboarder sb)
        {
            var parent = (Transform)fSbRespawnParent.GetValue(sb);
            var passed = (List<int>)fSbPassedPoints.GetValue(sb);
            int n = parent.childCount;
            Vector3 me = sb.transform.position;

            if (string.IsNullOrEmpty(LoadedAssetBundle))
            {
                for (int i = 0; i < n; i++)
                {
                    var p = parent.GetChild(i);
                    var d = me - p.position;
                    if (d.sqrMagnitude < 900f && Vector3.Dot(d, p.forward) > 0f) { passed.Remove(i); passed.Add(i); }
                }
                return;
            }

            // Markers are placed at build time and never move; a new scene brings a new
            // parent, and a dropped marker changes the count, so either one rebuilds.
            if (!ReferenceEquals(parent, _rsParent) || n != _rsCount || _rsParent == null)
            {
                if (_rsPos.Length < n) { _rsPos = new Vector3[n]; _rsFwd = new Vector3[n]; }
                for (int i = 0; i < n; i++)
                {
                    var p = parent.GetChild(i);
                    _rsPos[i] = p.position;
                    _rsFwd[i] = p.forward;
                }
                _rsParent = parent;
                _rsCount = n;
            }

            for (int i = 0; i < n; i++)
            {
                float dx = me.x - _rsPos[i].x, dy = me.y - _rsPos[i].y, dz = me.z - _rsPos[i].z;
                if (dx * dx + dy * dy + dz * dz >= 900f) continue;
                var f = _rsFwd[i];
                if (dx * f.x + dy * f.y + dz * f.z > 0f) { passed.Remove(i); passed.Add(i); }
            }
        }
    }

    [HarmonyPatch(typeof(Snowboarder), "Simulate")]
    public class Snowboarder_Simulate_RespawnScan
    {
        // TM 27655088 dropped passedPoints and the marker loop with it, so there is
        // nothing to speed up. The patch is still needed on 27171580..27484041.
        static bool Prepare() { return Plugin.HasRespawnScanLoop; }

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            var getChild = AccessTools.Method(typeof(Transform), nameof(Transform.GetChild));
            var childCount = AccessTools.PropertyGetter(typeof(Transform), nameof(Transform.childCount));
            var parentField = AccessTools.Field(typeof(Snowboarder), "respawnPointsParent");

            System.Func<CodeInstruction, bool> IsParent = c => c.opcode == OpCodes.Ldfld && Equals(c.operand, parentField);

            // body: ldarg.0; ldfld respawnPointsParent; ldloc i; callvirt GetChild
            int body = -1;
            for (int i = 1; i + 2 < code.Count; i++)
                if (IsParent(code[i]) && code[i + 1].IsLdloc() && code[i + 2].Calls(getChild)) { body = i - 1; break; }
            // tail: ldarg.0; ldfld respawnPointsParent; callvirt get_childCount; blt
            int tail = -1;
            for (int i = body + 1; body > 0 && i + 2 < code.Count; i++)
                if (IsParent(code[i]) && code[i + 1].Calls(childCount)
                    && (code[i + 2].opcode == OpCodes.Blt || code[i + 2].opcode == OpCodes.Blt_S)) { tail = i + 2; break; }
            // head: ldc.i4.0; stloc i; br cond — right before the body
            int head = body - 3;
            if (body < 3 || tail < 0 || code[head].opcode != OpCodes.Ldc_I4_0 || !code[head + 1].IsStloc()
                || (code[head + 2].opcode != OpCodes.Br && code[head + 2].opcode != OpCodes.Br_S))
            {
                Plugin.Log.LogWarning("[RespawnScan] Snowboarder.Simulate: respawn-marker loop not found — left stock (big maps stay slow)");
                return code;
            }
            // Nothing outside the loop may jump into it.
            var inner = new HashSet<Label>();
            for (int i = head + 1; i <= tail; i++) foreach (var l in code[i].labels) inner.Add(l);
            for (int i = 0; i < code.Count; i++)
            {
                if (i >= head && i <= tail) continue;
                if (code[i].operand is Label l && inner.Contains(l)
                    || code[i].operand is Label[] ls && System.Array.Exists(ls, inner.Contains))
                {
                    Plugin.Log.LogWarning("[RespawnScan] Snowboarder.Simulate: outside branch into the respawn loop — left stock");
                    return code;
                }
            }
            var call = new CodeInstruction(OpCodes.Ldarg_0);
            call.labels.AddRange(code[head].labels);
            code.RemoveRange(head, tail - head + 1);
            code.InsertRange(head, new[]
            {
                call,
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(Plugin), nameof(Plugin.ScanRespawnPoints))),
            });
            Plugin.Log.LogInfo("[RespawnScan] Snowboarder.Simulate: respawn-marker loop replaced with cached scan");
            return code;
        }
    }
}
