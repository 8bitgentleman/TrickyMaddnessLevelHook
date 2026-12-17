using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace TrickyMaddnessLevelHook
{
    // RaceLine.Distance(pos) is a linear scan over every segment with no
    // early-out, and LevelManager.FixedUpdate calls it for every rider from every
    // per-view UpdateRacePosition each physics step. On a whole-mountain chain
    // (thousands of race-line points, 50 Hz) that alone measured 16.7 ms/frame —
    // the largest single cost on the map. The line cannot be thinned: its density
    // is respawn-marker density (ssx/CLAUDE.md). So the SCAN is replaced, not the
    // data: an XZ uniform grid of segment AABBs searched in expanding rings, which
    // stops once no unvisited segment can be closer than the best found.
    //
    // ⚠️ Must return exactly what the stock loop returns. Per segment it computes
    //   t = Clamp(Dot(pos - p[i], n[i]), 0, len[i]);  d = Distance(p[i] + n[i]*t, pos)
    // keeps the FIRST strict minimum (`bge.un` skip: NaN never wins, ties keep the
    // lower index) and returns seg[i].distance + t, or +Infinity with no segments.
    // The same Unity calls are used here in the same argument order, ties break on
    // index, and pruning keeps a slack so a pruned segment's float d is strictly
    // greater than the winner's. Custom bundles only — built-in courses run stock.
    internal sealed class RaceLineIndex
    {
        static readonly ConditionalWeakTable<RaceLine, RaceLineIndex> _table = new ConditionalWeakTable<RaceLine, RaceLineIndex>();
        // Typed FieldRefAccess fails to compile here (the game's List<> is the
        // netstandard facade's, ours mscorlib's), so read it as a plain IList.
        static readonly System.Reflection.FieldInfo fSegments = AccessTools.Field(typeof(RaceLine), "segments");

        System.Collections.IList _segRef;
        int _n;
        Vector3[] _p, _nrm;
        float[] _len, _dist;
        float _minX, _minZ, _cell;
        int _nx, _nz;
        int[] _cellStart, _items;
        int[] _stamp;
        int _gen;
        int _selfChecks;

        internal static void Invalidate(RaceLine rl) { if (rl != null) _table.Remove(rl); }

        static RaceLineIndex Get(RaceLine rl)
        {
            var segs = fSegments?.GetValue(rl) as System.Collections.IList;
            if (segs == null || rl.points == null || segs.Count == 0 || rl.points.Count < segs.Count) return null;
            if (_table.TryGetValue(rl, out var idx) && ReferenceEquals(idx._segRef, segs) && idx._n == segs.Count) return idx;
            _table.Remove(rl);
            idx = new RaceLineIndex();
            idx.Build(rl, segs);
            _table.Add(rl, idx);
            return idx;
        }

        void Build(RaceLine rl, System.Collections.IList segs)
        {
            _segRef = segs; _n = segs.Count;
            _p = new Vector3[_n]; _nrm = new Vector3[_n]; _len = new float[_n]; _dist = new float[_n];
            float minX = float.MaxValue, minZ = float.MaxValue, maxX = float.MinValue, maxZ = float.MinValue;
            double lenSum = 0;
            for (int i = 0; i < _n; i++)
            {
                _p[i] = rl.points[i].position;
                var sg = (RaceLine.Segment)segs[i];
                _nrm[i] = sg.Normal();
                _len[i] = sg.Length();
                _dist[i] = sg.Distance();
                Vector3 q = _p[i] + _nrm[i] * _len[i];
                minX = Mathf.Min(minX, Mathf.Min(_p[i].x, q.x)); maxX = Mathf.Max(maxX, Mathf.Max(_p[i].x, q.x));
                minZ = Mathf.Min(minZ, Mathf.Min(_p[i].z, q.z)); maxZ = Mathf.Max(maxZ, Mathf.Max(_p[i].z, q.z));
                lenSum += _len[i];
            }
            float ex = Mathf.Max(maxX - minX, 1e-3f), ez = Mathf.Max(maxZ - minZ, 1e-3f);
            // About one segment per cell, never smaller than ~2 average segments, and
            // capped so the grid stays under ~1M cells.
            float cell = Mathf.Max((float)(lenSum / _n) * 2f, Mathf.Sqrt(ex * ez / _n));
            cell = Mathf.Max(cell, Mathf.Sqrt(ex * ez / (1 << 20)));
            if (!(cell > 0f) || float.IsInfinity(cell)) cell = 1f;
            _cell = cell; _minX = minX; _minZ = minZ;
            _nx = Mathf.Max(1, (int)(ex / cell) + 1); _nz = Mathf.Max(1, (int)(ez / cell) + 1);

            var counts = new int[_nx * _nz + 1];
            var spans = new int[_n * 4];
            for (int pass = 0; pass < 2; pass++)
            {
                if (pass == 1)
                {
                    for (int c = 1; c <= _nx * _nz; c++) counts[c] += counts[c - 1];
                    _cellStart = (int[])counts.Clone();
                    _items = new int[counts[_nx * _nz]];
                }
                for (int i = 0; i < _n; i++)
                {
                    int x0, x1, z0, z1;
                    if (pass == 0)
                    {
                        Vector3 q = _p[i] + _nrm[i] * _len[i];
                        x0 = CellX(Mathf.Min(_p[i].x, q.x)); x1 = CellX(Mathf.Max(_p[i].x, q.x));
                        z0 = CellZ(Mathf.Min(_p[i].z, q.z)); z1 = CellZ(Mathf.Max(_p[i].z, q.z));
                        spans[i * 4] = x0; spans[i * 4 + 1] = x1; spans[i * 4 + 2] = z0; spans[i * 4 + 3] = z1;
                    }
                    else { x0 = spans[i * 4]; x1 = spans[i * 4 + 1]; z0 = spans[i * 4 + 2]; z1 = spans[i * 4 + 3]; }
                    for (int z = z0; z <= z1; z++)
                        for (int x = x0; x <= x1; x++)
                        {
                            int c = z * _nx + x;
                            if (pass == 0) counts[c + 1]++;
                            else _items[counts[c]++] = i;
                        }
                }
            }
            _stamp = new int[_n];
            Plugin.Log.LogInfo($"[RaceLineIndex] {_n} segments → {_nx}×{_nz} grid, cell {_cell:F1}");
        }

        int CellX(float x) => Mathf.Clamp((int)((x - _minX) / _cell), 0, _nx - 1);
        int CellZ(float z) => Mathf.Clamp((int)((z - _minZ) / _cell), 0, _nz - 1);

        // Exactly the stock per-segment arithmetic.
        float SegDist(int i, Vector3 position, out float t)
        {
            t = Mathf.Clamp(Vector3.Dot(position - _p[i], _nrm[i]), 0f, _len[i]);
            return Vector3.Distance(_p[i] + _nrm[i] * t, position);
        }

        float Query(Vector3 position)
        {
            if (++_gen == int.MaxValue) { Array.Clear(_stamp, 0, _n); _gen = 1; }
            float best = float.PositiveInfinity, result = float.PositiveInfinity;
            int bestIdx = int.MaxValue;
            int cx = CellX(position.x), cz = CellZ(position.z);
            for (int r = 0; ; r++)
            {
                int ax = cx - r, bx = cx + r, az = cz - r, bz = cz + r;
                for (int z = az; z <= bz; z++)
                {
                    if (z < 0 || z >= _nz) continue;
                    bool edgeRow = z == az || z == bz;
                    int step = edgeRow ? 1 : Math.Max(1, bx - ax);
                    for (int x = ax; x <= bx; x += step)
                    {
                        if (x < 0 || x >= _nx) continue;
                        int c = z * _nx + x;
                        for (int k = _cellStart[c], e = _cellStart[c + 1]; k < e; k++)
                        {
                            int i = _items[k];
                            if (_stamp[i] == _gen) continue;
                            _stamp[i] = _gen;
                            float d = SegDist(i, position, out float t);
                            if (d < best || (d == best && i < bestIdx)) { best = d; bestIdx = i; result = _dist[i] + t; }
                        }
                    }
                }
                // Lower bound for anything outside the visited square: distance from
                // pos to each side that still has grid beyond it.
                bool more = false; float bound = float.PositiveInfinity;
                if (ax > 0) { more = true; bound = Mathf.Min(bound, position.x - (_minX + ax * _cell)); }
                if (bx < _nx - 1) { more = true; bound = Mathf.Min(bound, (_minX + (bx + 1) * _cell) - position.x); }
                if (az > 0) { more = true; bound = Mathf.Min(bound, position.z - (_minZ + az * _cell)); }
                if (bz < _nz - 1) { more = true; bound = Mathf.Min(bound, (_minZ + (bz + 1) * _cell) - position.z); }
                if (!more) break;
                if (best < bound * 0.9999f - 0.05f) break;
            }
            return result;
        }

        float Brute(Vector3 position)
        {
            float best = float.PositiveInfinity, result = float.PositiveInfinity;
            for (int i = 0; i < _n; i++)
            {
                float d = SegDist(i, position, out float t);
                if (d < best) { best = d; result = _dist[i] + t; }
            }
            return result;
        }

        static bool _disabled;

        internal static bool TryGetDistance(RaceLine rl, Vector3 position, out float result)
        {
            result = 0f;
            if (_disabled || string.IsNullOrEmpty(Plugin.LoadedAssetBundle) || rl == null) return false;
            var idx = Get(rl);
            if (idx == null) return false;
            result = idx.Query(position);
            // Self-check the first queries of each index against the full scan; any
            // disagreement disables the index for the session and logs loudly.
            if (idx._selfChecks < 500)
            {
                idx._selfChecks++;
                float b = idx.Brute(position);
                if (!(b == result || (float.IsNaN(b) && float.IsNaN(result))))
                {
                    _disabled = true;
                    Plugin.Log.LogError($"[RaceLineIndex] MISMATCH at {position}: grid {result} vs scan {b} — index disabled, stock Distance from here on");
                    result = b;
                }
                else if (idx._selfChecks == 500)
                    Plugin.Log.LogInfo("[RaceLineIndex] 500/500 self-checks matched the full scan");
            }
            return true;
        }
    }

    // TM 27451643 renamed GetDistance -> Distance (body unchanged, IL-diffed).
    [HarmonyPatch(typeof(RaceLine), "Distance")]
    public class RaceLine_GetDistance_Index
    {
        static bool Prefix(RaceLine __instance, Vector3 position, ref float __result)
        {
            if (RaceLineIndex.TryGetDistance(__instance, position, out float r)) { __result = r; return false; }
            return true;
        }
    }

    [HarmonyPatch(typeof(RaceLine), "CalculateSegments")]
    public class RaceLine_CalculateSegments_Invalidate
    {
        static void Postfix(RaceLine __instance) => RaceLineIndex.Invalidate(__instance);
    }
}
