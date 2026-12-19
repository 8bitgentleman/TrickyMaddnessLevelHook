using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using UnityEngine.LowLevel;

namespace TrickyMaddnessLevelHook
{
    // Splits each frame into Unity's own PlayerLoop phases (physics simulate vs
    // FixedUpdate scripts vs Update scripts vs render) by inserting a stopwatch
    // marker before every second-level system. PerfHarness reads and resets it in
    // its 5-second [Perf] line. Exists because the game runs under Rosetta with
    // Mono JIT code, so `sample` shows nothing but unsymbolised addresses — this
    // is the only way to tell WHICH part of a slow frame is slow.
    // Debug-only: installed by PerfHarness, and the saved loop is put back on
    // level exit so nothing outlives the harness.
    internal static class FrameProfiler
    {
        static readonly Stopwatch Sw = Stopwatch.StartNew();
        static readonly Dictionary<string, double> Acc = new Dictionary<string, double>();
        static string _open;
        static double _openAt;
        static int _fixedSteps;
        static PlayerLoopSystem? _saved;

        internal static void Install()
        {
            if (_saved != null) return;
            var root = PlayerLoop.GetCurrentPlayerLoop();
            _saved = root;
            var phases = root.subSystemList.ToArray();
            for (int p = 0; p < phases.Length; p++)
            {
                var kids = phases[p].subSystemList;
                if (kids == null || kids.Length == 0) continue;
                string phase = phases[p].type != null ? phases[p].type.Name : "?";
                var list = new List<PlayerLoopSystem>();
                for (int k = 0; k < kids.Length; k++)
                {
                    string name = phase + "." + (kids[k].type != null ? kids[k].type.Name : "?");
                    bool firstFixed = phase == "FixedUpdate" && k == 0;
                    list.Add(Marker(name, firstFixed));
                    list.Add(kids[k]);
                }
                list.Add(Marker(null, false));
                phases[p].subSystemList = list.ToArray();
            }
            root.subSystemList = phases;
            PlayerLoop.SetPlayerLoop(root);
        }

        internal static void Uninstall()
        {
            if (_saved == null) return;
            PlayerLoop.SetPlayerLoop(_saved.Value);
            _saved = null;
            _open = null;
        }

        static PlayerLoopSystem Marker(string name, bool countsFixedStep)
        {
            return new PlayerLoopSystem
            {
                type = typeof(FrameProfiler),
                updateDelegate = () =>
                {
                    double t = Sw.Elapsed.TotalMilliseconds;
                    if (_open != null)
                    {
                        Acc.TryGetValue(_open, out double v);
                        Acc[_open] = v + (t - _openAt);
                    }
                    _open = name;
                    _openAt = t;
                    if (countsFixedStep) _fixedSteps++;
                }
            };
        }

        // Top phases as "ms per frame", then reset.
        internal static string TakeReport(int frames, int top = 6)
        {
            if (_saved == null || frames <= 0) return "";
            var parts = Acc.OrderByDescending(kv => kv.Value).Take(top)
                .Select(kv => $"{kv.Key.Replace("Update.", ".").Replace("ScriptRunBehaviour", "Scripts")} {kv.Value / frames:F1}");
            string s = $" | fixed steps/frame {(float)_fixedSteps / frames:F2} | ms/frame: " + string.Join(", ", parts);
            Acc.Clear();
            _fixedSteps = 0;
            return s;
        }
    }
}
