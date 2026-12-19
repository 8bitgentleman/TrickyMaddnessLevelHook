using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection.Emit;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace TrickyMaddnessLevelHook
{
    public partial class Plugin
    {
        static void WireDestructibles(BuildContext ctx, List<string> blocks)
        {
            var levelManagerMaker = ctx.Maker;
            // Smashable glass / breakables. Naming contract with SSXImporter.BuildProps:
            // a GO named "Destructible_<orig>" carries the intact model (render mesh, NO
            // collider) plus inactive "Frag_<i>" children (per-shard meshes) and optional
            // "DisableRef_<name>" markers. We wire the game's own Destructible on it, plus a
            // Hook-side Smashable that DRIVES the break. WHY not rely on the game's trigger:
            // Snowboarder.OnTriggerEnter does call Destructible.Break, but only if the pane's
            // trigger fires an enter event for the rider's CharacterController — unreliable
            // for us (the rider crosses at 150-190 mph → ~1.5 m/tick, tunnelling a thin pane;
            // and a bundle-added trigger on the glass layer isn't guaranteed to fire against
            // the rider's layer). Smashable does a SWEPT test instead (can't tunnel) and calls
            // the public Break directly. The BoxCollider (render-mesh bounds, min 0.3 m thick)
            // is a geometry carrier for Smashable and for Break's GetComponent<Collider>() —
            // Smashable DISABLES it at runtime; layer 2 (the game's glass layer, excluded from
            // the ground SphereCast) keeps an intact pane from ever reading as ground. Private
            // serialized List<T>/string fields arrive null on runtime-added components
            // (feature 7): Traverse-set all four — lists may be empty but NEVER null
            // (Break foreach-es fragmentList; soundName null would PostEvent(null)).
            int smashWired = 0, smashFrags = 0;
            foreach (var sceneRoot in levelManagerMaker.gameObject.scene.GetRootGameObjects())
            {
                foreach (var t in sceneRoot.GetComponentsInChildren<Transform>(true))
                {
                    if (!t.name.StartsWith("Destructible_")) continue;
                    var dGO = t.gameObject;
                    if (dGO.GetComponent<Destructible>() != null) continue; // already wired
                    var box = dGO.AddComponent<BoxCollider>();
                    var dmf = dGO.GetComponent<MeshFilter>();
                    if (dmf != null && dmf.sharedMesh != null)
                    {
                        var b = dmf.sharedMesh.bounds;
                        box.center = b.center;
                        box.size = Vector3.Max(b.size, new Vector3(0.3f, 0.3f, 0.3f));
                    }
                    box.isTrigger = true;
                    dGO.layer = 2;
                    var frags = new List<DestructibleFragment>();
                    var disables = new List<GameObject>();
                    foreach (Transform child in t)
                    {
                        if (child.name.StartsWith("Frag_"))
                        {
                            child.gameObject.SetActive(false);
                            child.gameObject.layer = 0;
                            frags.Add(child.gameObject.AddComponent<DestructibleFragment>());
                        }
                        else if (child.name.StartsWith("DisableRef_"))
                        {
                            // Resolve by original instance name; the scene GO may carry a
                            // pipeline prefix (UVScroll_/PhysProp_). Unresolved refs are
                            // fine — megaple's invisible Glass_Surface proxies are dropped
                            // at import, and the pane needs no wall (it's a pure trigger).
                            string target = child.name.Substring("DisableRef_".Length);
                            var found = FindSceneGOByInstanceName(levelManagerMaker.gameObject.scene, target);
                            if (found != null) disables.Add(found);
                        }
                    }
                    var destr = dGO.AddComponent<Destructible>();
                    SetGameField(fDestrFragmentList, "Destructible.fragmentList", destr, frags);
                    SetGameField(fDestrDisableList, "Destructible.disableList", destr, disables);
                    SetGameField(fDestrHideSelf, "Destructible.hideSelf", destr, true);
                    SetGameField(fDestrSoundName, "Destructible.soundName", destr, "Play_GlassSmash_Large");
                    dGO.AddComponent<Smashable>(); // drives Break via swept detection; disables the box
                    smashWired++; smashFrags += frags.Count;
                }
            }
            if (smashWired > 0)
                Log.LogInfo($"[Destructible] wired {smashWired} smashable(s) with {smashFrags} shard fragment(s)");
            blocks.Add($"destructible={smashWired}/{smashFrags}");
            LoadClock.Mark("Destructible");
        }
    }

    // Drives the game's own Destructible.Break on a smashable pane/prop when the rider
    // rides through it. WHY NOT the game's trigger path: Snowboarder.OnTriggerEnter DOES
    // call Destructible.Break(velocity) — but only when a live trigger fires an enter
    // event for the rider's CharacterController, and that path is unreliable for us: the
    // rider crosses at 150-190 mph (~70-85 m/s → ~1.5 m per fixed tick) so a thin pane
    // trigger is tunnelled between discrete overlap samples, and a bundle-added trigger on
    // the game's glass layer isn't guaranteed to fire against the rider's layer. So we
    // drive Break ourselves with a SWEPT test (segment from the rider's previous origin to
    // its current one vs the box), which can't tunnel. Same collider-free design as Wind/
    // Teleport: the BoxCollider is a geometry carrier, DISABLED at runtime (a live trigger
    // on a cast-included layer would perturb the rider) — but kept present, because
    // Destructible.Break calls GetComponent<Collider>().enabled=false and would NPE without
    // one. One-shot: Break has no re-entry guard (it re-launches every fragment), so we
    // Destroy this component after the first hit.
    public class Smashable : MonoBehaviour
    {
        const float RiderRadiusWorld = 0.6f; // ~capsule radius; catch margin, scale-folded

        Destructible _destr;
        Vector3 _center;                     // box centre, local (unscaled) space
        Vector3 _half = new Vector3(0.15f, 0.15f, 0.15f);

        // ONE driver tests every Smashable per physics step, not one FixedUpdate each.
        // Per-component FixedUpdate shipped first and was measured on On Tour's Big Race
        // (569 smashables, 9 riders, 2.5 steps/frame): 1,400 calls and ~6.5 ms a frame,
        // almost all of it on boxes no rider was anywhere near. The driver keeps one
        // world-space previous position per rider and rejects a box with a bounding-sphere
        // test before paying for the two InverseTransformPoints of the exact swept test.
        static readonly List<Smashable> _all = new List<Smashable>();
        static Driver _driver;

        void Awake()
        {
            _destr = GetComponent<Destructible>();
            var box = GetComponent<BoxCollider>();
            if (box != null)
            {
                _center = box.center;
                _half = box.size * 0.5f;
                box.enabled = false; // geometry carrier only — never a live collider
            }
            if (_destr == null) { enabled = false; return; }
            _all.Add(this);
            _gridDirty = true;
            if (_driver == null)
                _driver = new GameObject("HookSmashableDriver").AddComponent<Driver>();
        }

        void OnDestroy() { _all.Remove(this); }

        // Swept test against this box for one rider. Positions are world space.
        bool Hit(Vector3 prevW, Vector3 curW)
        {
            // Fold the rider's world catch-radius into local (unscaled) units so the margin
            // is a constant ~0.6 m in the world regardless of map WorldScale (the box is
            // authored at unit scale; the transform carries the scale-up).
            float ls = transform.lossyScale.x;
            float m = ls > 1e-4f ? RiderRadiusWorld / ls : RiderRadiusWorld;
            Vector3 half = _half + new Vector3(m, m, m);
            return SegmentHitsBox(transform.InverseTransformPoint(prevW),
                                  transform.InverseTransformPoint(curW), _center, half);
        }

        // World bounding sphere of the (margin-grown) box. Uses the largest lossy-scale
        // axis so a non-uniform scale can only make the sphere too big, never too small.
        float WorldRadius(out Vector3 c)
        {
            Vector3 s = transform.lossyScale;
            float k = Mathf.Max(Mathf.Abs(s.x), Mathf.Max(Mathf.Abs(s.y), Mathf.Abs(s.z)));
            c = transform.TransformPoint(_center);
            // Hit's margin is RiderRadiusWorld / lossyScale.x in LOCAL units on every
            // axis, so in the world it reaches that × k per axis; √3 covers the corner.
            float ls = Mathf.Abs(s.x);
            float m = ls > 1e-4f ? RiderRadiusWorld / ls : RiderRadiusWorld;
            return (_half.magnitude + m * 1.7321f) * k + 0.01f;
        }

        // Smashables are static scenery, so each one's world bounding sphere is computed
        // once and bucketed into a uniform grid; a rider step then tests only the cells its
        // swept segment touches. The flat all-smashables x all-riders loop was measured at
        // ~1.9 ms a step on the Big Race chain (569 smashables, 9 riders, ~2 steps/frame),
        // nearly all of it transform reads on boxes kilometres from any rider.
        // ⚠️ Assumes a smashable never moves after the level is built — one parented to a
        // mover would be tested where it stood on the first step.
        static bool _gridDirty = true;

        class Driver : MonoBehaviour
        {
            struct Cached { public Smashable s; public Vector3 c; public float r; }

            Snowboarder[] _riders;
            readonly Dictionary<Snowboarder, Vector3> _prev = new Dictionary<Snowboarder, Vector3>();
            readonly Dictionary<long, List<Cached>> _grid = new Dictionary<long, List<Cached>>();
            float _cell = 32f, _maxR;

            static long Key(int x, int y, int z) =>
                (((long)x & 0x1FFFFF) << 42) | (((long)y & 0x1FFFFF) << 21) | ((long)z & 0x1FFFFF);

            void Rebuild()
            {
                _grid.Clear();
                _maxR = 0f;
                var tmp = new List<Cached>(_all.Count);
                for (int j = _all.Count - 1; j >= 0; j--)
                {
                    var s = _all[j];
                    if (s == null || s._destr == null) { if (s != null) Destroy(s); _all.RemoveAt(j); continue; }
                    float r = s.WorldRadius(out Vector3 c);
                    tmp.Add(new Cached { s = s, c = c, r = r });
                    if (r > _maxR) _maxR = r;
                }
                _cell = Mathf.Max(32f, 4f * _maxR);
                foreach (var e in tmp)
                {
                    long k = Key(Mathf.FloorToInt(e.c.x / _cell), Mathf.FloorToInt(e.c.y / _cell), Mathf.FloorToInt(e.c.z / _cell));
                    if (!_grid.TryGetValue(k, out var list)) _grid[k] = list = new List<Cached>(4);
                    list.Add(e);
                }
                _gridDirty = false;
            }

            bool RidersStale()
            {
                if (_riders == null || _riders.Length == 0) return true;
                for (int i = 0; i < _riders.Length; i++) if (_riders[i] == null) return true;
                return false;
            }

            void FixedUpdate()
            {
                if (_all.Count == 0) { Destroy(gameObject); _driver = null; return; }
                if (RidersStale())
                {
                    _riders = UnityEngine.Object.FindObjectsOfType<Snowboarder>();
                    if (_riders.Length == 0) return; // riders not spawned yet
                }
                if (_gridDirty) Rebuild();

                for (int i = 0; i < _riders.Length; i++)
                {
                    var rider = _riders[i];
                    Vector3 p1 = rider.transform.position;
                    if (!_prev.TryGetValue(rider, out var p0)) p0 = p1; // first tick: point test
                    _prev[rider] = p1;

                    Vector3 lo = Vector3.Min(p0, p1) - Vector3.one * _maxR;
                    Vector3 hi = Vector3.Max(p0, p1) + Vector3.one * _maxR;
                    int x0 = Mathf.FloorToInt(lo.x / _cell), x1 = Mathf.FloorToInt(hi.x / _cell);
                    int y0 = Mathf.FloorToInt(lo.y / _cell), y1 = Mathf.FloorToInt(hi.y / _cell);
                    int z0 = Mathf.FloorToInt(lo.z / _cell), z1 = Mathf.FloorToInt(hi.z / _cell);
                    Vector3 d = p1 - p0;
                    float dd = d.sqrMagnitude;

                    for (int x = x0; x <= x1; x++)
                    for (int y = y0; y <= y1; y++)
                    for (int z = z0; z <= z1; z++)
                    {
                        if (!_grid.TryGetValue(Key(x, y, z), out var list)) continue;
                        for (int k = list.Count - 1; k >= 0; k--)
                        {
                            var e = list[k];
                            if (e.s == null) { list.RemoveAt(k); continue; }
                            // Point-to-segment distance against the cached sphere: cheap, exact reject.
                            float t = dd > 1e-12f ? Mathf.Clamp01(Vector3.Dot(e.c - p0, d) / dd) : 0f;
                            if ((p0 + d * t - e.c).sqrMagnitude > e.r * e.r) continue;
                            if (!e.s.isActiveAndEnabled || !e.s.Hit(p0, p1)) continue;

                            Vector3 vel = Traverse.Create(rider).Field("velocity").GetValue<Vector3>();
                            e.s._destr.Break(vel);
                            list.RemoveAt(k);
                            _all.Remove(e.s);
                            Destroy(e.s); // one-shot — Break re-launches every fragment if called twice
                        }
                    }
                }
            }
        }

        // Slab test: does segment p0->p1 intersect the AABB centred at c with half-extents h?
        // internal because AvalancheHazard runs the identical test in world space.
        internal static bool SegmentHitsBox(Vector3 p0, Vector3 p1, Vector3 c, Vector3 h)
        {
            Vector3 d = p1 - p0;
            float tmin = 0f, tmax = 1f;
            for (int a = 0; a < 3; a++)
            {
                float o = p0[a] - c[a], di = d[a], ha = h[a];
                if (Mathf.Abs(di) < 1e-8f)
                {
                    if (o < -ha || o > ha) return false; // parallel to slab and outside it
                }
                else
                {
                    float t1 = (-ha - o) / di, t2 = (ha - o) / di;
                    if (t1 > t2) { var tmp = t1; t1 = t2; t2 = tmp; }
                    if (t1 > tmin) tmin = t1;
                    if (t2 < tmax) tmax = t2;
                    if (tmin > tmax) return false;
                }
            }
            return true;
        }
    }
}
