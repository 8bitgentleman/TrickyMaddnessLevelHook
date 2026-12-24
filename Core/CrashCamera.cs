using HarmonyLib;
using System.Reflection;
using UnityEngine;

namespace TrickyMaddnessLevelHook
{
    // The crash camera on custom maps: it drifted far from the rider and often
    // out of the course, which never happens on TM's own four courses.
    //
    // What the game does while the rider is dead (PlayerCamera.Update, IL):
    //     smoothedHipsPosition = hips.position * 0.1 + smoothedHipsPosition * 0.9;
    // once per FRAME with no deltaTime, and the camera orbits that point. Two
    // things make that go wrong on our maps and not on TM's:
    //   - The ragdoll is flung at our much higher speeds (scale 139–278 courses),
    //     so the hips run away from a point that closes only 10% of the gap a
    //     frame — and at a heavy map's low frame rate, fewer frames, more lag.
    //   - The ragdoll's only stock way out of a fall is OnRagdollCollision with
    //     an OOB-layer collider. TM's courses are boxed in by them; ours have a
    //     handful, so a ragdoll that leaves the course falls until the player
    //     holds respawn, and the camera follows it down.
    // PlayerCamera_CrashFollow fixes the first, Snowboarder_CrashKillFloor the
    // second. Both are custom-map only (LoadedAssetBundle), so built-in courses
    // keep stock behaviour (invariant §20).
    [HarmonyPatch(typeof(PlayerCamera), "Update")]
    public class PlayerCamera_CrashFollow
    {
        // Plain FieldInfo, not AccessTools.FieldRefAccess: mcs can't compile the
        // ref-returning delegate it hands back.
        static readonly FieldInfo fTarget = AccessTools.Field(typeof(PlayerCamera), "target");
        static readonly FieldInfo fHips = AccessTools.Field(typeof(PlayerCamera), "hips");
        static readonly FieldInfo fDead = AccessTools.Field(typeof(PlayerCamera), "dead");
        static readonly FieldInfo fSmoothed = AccessTools.Field(typeof(PlayerCamera), "smoothedHipsPosition");

        // The game's 0.1-per-frame blend, read as 60 fps. GUESS that TM was tuned
        // at 60 — it is the rate that makes the stock constant a sensible lag.
        const float StockRate = 60f;
        // How far the follow point may trail the hips. GUESS, not measured: about
        // a body length, enough to keep the stock "camera settles after the hit"
        // feel without letting it trail out of the course.
        const float MaxTrail = 1.5f;

        // Runs before the game's own blend and pre-sets smoothedHipsPosition so
        // that blend lands exactly on the point we want. Only in the steady dead
        // state (dead already true): the first dead frame snaps to the hips in the
        // game's own code and needs no help.
        [HarmonyPrefix]
        public static void Prefix(PlayerCamera __instance)
        {
            if (string.IsNullOrEmpty(Plugin.LoadedAssetBundle)) return;
            if (fTarget == null || fHips == null || fDead == null || fSmoothed == null) return;
            var target = fTarget.GetValue(__instance) as Rider;
            var hips = fHips.GetValue(__instance) as Transform;
            if (target == null || hips == null) return;
            if (!(bool)fDead.GetValue(__instance) || !target.Dead()) return;

            Vector3 h = hips.position;
            Vector3 s = (Vector3)fSmoothed.GetValue(__instance);
            // Frame-rate independent version of the stock blend.
            float k = 1f - Mathf.Pow(0.9f, Time.deltaTime * StockRate);
            Vector3 want = Vector3.Lerp(s, h, k);
            Vector3 off = want - h;
            if (off.sqrMagnitude > MaxTrail * MaxTrail) want = h + off.normalized * MaxTrail;
            // Game then computes h*0.1 + s'*0.9; solve for s' so that equals want.
            fSmoothed.SetValue(__instance, (want - 0.1f * h) / 0.9f);
        }
    }

    [HarmonyPatch(typeof(Snowboarder), "FixedUpdate")]
    public class Snowboarder_CrashKillFloor
    {
        // How far the ragdoll's hips may get from where the rider last had the
        // course under them before we call it gone. GUESSES, not measured: a real
        // tumble down a steep face stays well inside these, and anything past them
        // is off the course — there is nothing on a downhill course 40 m below
        // the last contact, or 80 m to the side of it, to land on and ride away.
        const float MaxDrop = 40f;
        const float MaxReach = 80f;

        // Private on Snowboarder; the game's own OOB branch calls it. Takes the target
        // marker up to TM 27484041; since 27655088 it takes nothing and picks
        // PointAhead(transform.position) itself. Looked up without argument types so
        // one DLL works on both.
        static readonly MethodInfo mRespawn =
            AccessTools.Method(typeof(Snowboarder), "Respawn");
        static readonly bool respawnTakesPoint =
            mRespawn != null && mRespawn.GetParameters().Length == 1;

        // Set only around our own Respawn() call, so the marker it picks for itself is
        // chosen from the last contact instead of the rider (Snowboarder_PointAhead_Aim).
        internal static Vector3? AimFrom;
        static readonly FieldInfo fController =
            AccessTools.Field(typeof(Snowboarder), "snowboardController");

        [HarmonyPostfix]
        public static void Postfix(Snowboarder __instance)
        {
            if (__instance == null || mRespawn == null || fController == null) return;
            if (string.IsNullOrEmpty(Plugin.LoadedAssetBundle)) return;
            // CPU riders only. The player's way out of a crash is the stock one —
            // hold respawn once deathTimer passes 1.5 s — and respawning them for
            // it skipped that and felt far faster than the base game (playtest
            // 2026-12-19). The camera clamp above is what fixes the player's view.
            if (!(fController.GetValue(__instance) is AISnowboarder)) return;
            // Same gate as the game's own respawn input: dead, not finished.
            if (!__instance.Dead() || !__instance.CanRespawn()) return;
            Vector3 ground;
            if (!Snowboarder_Respawn.LastGround.TryGetValue(__instance.GetInstanceID(), out ground)) return;
            var hips = __instance.hipsTransform;
            if (hips == null) return;
            Vector3 d = hips.position - ground;
            bool dropped = d.y < -MaxDrop;
            bool flung = new Vector2(d.x, d.z).sqrMagnitude > MaxReach * MaxReach;
            if (!dropped && !flung) return;

            // The game's own OOB path, aimed from the last contact rather than the
            // body, so it can't land further down than the rider actually rode.
            // Goes through Snowboarder_Respawn's prefix/postfix like any respawn,
            // so the loop guard and fall clamp still apply.
            var to = __instance.PointAhead(ground);
            if (to == null) return;
            Plugin.Log.LogInfo($"[Respawn] crash kill floor: {__instance.name} "
                + $"[{__instance.GetInstanceID()}] ragdoll {(dropped ? "fell" : "flung")} "
                + $"{d.magnitude:0} m from last contact {ground} -> respawn");
            if (respawnTakesPoint) { mRespawn.Invoke(__instance, new object[] { to }); return; }
            AimFrom = ground;
            try { mRespawn.Invoke(__instance, null); }
            finally { AimFrom = null; }
        }
    }

    // Inert except inside Snowboarder_CrashKillFloor's own Respawn() call.
    [HarmonyPatch(typeof(Snowboarder), "PointAhead")]
    public class Snowboarder_PointAhead_Aim
    {
        [HarmonyPrefix]
        public static void Prefix(ref Vector3 __0)
        {
            if (Snowboarder_CrashKillFloor.AimFrom.HasValue)
                __0 = Snowboarder_CrashKillFloor.AimFrom.Value;
        }
    }
}
