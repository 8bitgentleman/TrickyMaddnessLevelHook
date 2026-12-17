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
        // What LoadLevelManager's blocks share: the three maker objects found up
        // front, the LevelManager once it is instantiated, and the race line once
        // built (the respawn markers are sampled off it). Nothing else crosses blocks.
        internal sealed class BuildContext
        {
            public MakerLevelData Maker;
            public MakerSpawnPoint SpawnPoint;
            public MakerRespawnPoints RespawnPoints;
            public LevelManager LevelManager;
            public RaceLine RaceLine;
        }

        public static void LoadLevelManager()
        {
            LoadClock.Mark("Unity scene load (bundle -> MakerLevelData.Awake)");
            var ctx = FindMakers();

            // Order: pin -> ground-snap -> gate -> launch redirect. The pin moves the start before anything reads it (§25).
            ApplyTestPin(ctx);

            SnapStartMarkers(ctx);
            ApplyLevelEntry(ctx);

            PlaceStartingGate(ctx);

            AddStartLaunchRedirect(ctx);

            //Insert Level Manager
            var LevelManagerObject = Resources.Load<GameObject>("game/levelmanager");
            var gameObject = Instantiate(LevelManagerObject, ctx.Maker.transform);

            var levelManager = gameObject.GetComponent<LevelManager>();
            ctx.LevelManager = levelManager;

            //Set Level Manager Data Points
            SetGameField(fStartingGate, "LevelManager.startingGate", levelManager, ctx.SpawnPoint.transform);
            // A map with no MakerRespawnPoints still needs a parent: EnsureRespawnMarker fills it.
            var respawnParent = ctx.RespawnPoints != null ? ctx.RespawnPoints.transform : NewRespawnParent(ctx);
            SetGameField(fRespawnPointsParent, "LevelManager.respawnPointsParent", levelManager, respawnParent);

            //Create UI Hooks
            var hud = GetGameField(fHudPrefab, "LevelManager.hudPrefab", levelManager) as PlayerHUD;
            var TempObject = hud == null ? null : GetGameField(fSpeedLabel, "PlayerHUD.speedLabel", hud) as TextMeshProUGUI;
            var CanvasObjects = FindObjectsByType(typeof(MakerCanvas), FindObjectsSortMode.None) as MakerCanvas[];
            for (int i = 0; TempObject != null && i < CanvasObjects.Length; i++)
            {
                GameObject gameObject1 = Instantiate(TempObject.transform.gameObject, levelManager.transform.GetChild(0));
                gameObject1.SetActive(true);
                gameObject1.GetComponent<TextMeshProUGUI>().text = "NewText";
                CanvasObjects[i].Generate(gameObject1.GetComponent<TextMeshProUGUI>());
            }

            ConvertRails(ctx);

            BuildAIPaths(ctx);

            // Before the respawn markers, which are sampled off ctx.RaceLine.
            BuildRaceLine(ctx);

            BuildRaceLineRespawns(ctx);
            EnsureRespawnMarker(ctx);

            // One count per scene-scan block, logged unconditionally at the end in call
            // order, so a block that stops running (or moves) shows in a log diff even on
            // a map where it finds nothing. The per-block lines above only fire on > 0.
            var blocks = new List<string>();
            StripGlassColliders(ctx, blocks);

            ConvertPhysProps(ctx, blocks);

            // Before LowerScaledGems, which only sees the flakes once they carry Snowflake.
            ConvertSnowflakes(ctx, blocks);
            LowerScaledGems(ctx.Maker.gameObject.scene);

            AttachWindVolumes(ctx, blocks);

            AttachTeleportVolumes(ctx, blocks);

            AttachLaunchVolumes(ctx, blocks);

            AttachTriggerAnims(ctx, blocks);

            AttachAnimDoors(ctx, blocks);

            AttachMovingSurfaces(ctx, blocks);

            AttachParticleTriggers(ctx, blocks);

            // SkyFill -> DrawDist -> Skydome: SkydomeFollow samples the fill on enable, and both hook beginCameraRendering in subscription order.
            ReadSkyFill(ctx, blocks);

            AttachDrawDistance(ctx, blocks);

            AttachSkydomeFollow(ctx, blocks);

            AttachUVScrollers(ctx, blocks);

            WireDestructibles(ctx, blocks);

            SpawnFallingSnow(ctx, blocks);

            AttachGlowSprites(ctx, blocks);

            EnablePostFX(ctx, blocks);

            SpawnSnowGlitter(ctx, blocks);

            SpawnSsx3Painter(ctx);

            // After the skydome and terrain exist: the ramp drives their materials.
            SpawnLightingRamp(ctx, blocks);
            Log.LogInfo("[LevelBuild] blocks: " + string.Join(" ", blocks));

            // After every block that adds or converts a trigger, before LevelManager.Start.
            AdoptSnowflakes(ctx, levelManager);
            RegisterZones(ctx, levelManager);

            // Last: it belongs to the scene the player rides, and dies with it.
            SpawnPerfHarnessIfArmed();

            // NB: the open-top sky-fill is started from OnSceneLoaded (not here) —
            // SolidColorSky captures the ACTIVE scene name, which isn't the custom scene
            // yet at LoadLevelManager time, so starting it here exits immediately.
            LoadClock.Mark("LoadLevelManager tail");
        }

        static Transform NewRespawnParent(BuildContext ctx)
        {
            var go = new GameObject("RespawnPoints (Hook)");
            go.transform.SetParent(ctx.Maker.transform, false);
            return go.transform;
        }

        // TM 27171580: LevelManager.SpawnSnowboarder calls Snowboarder.SetRespawnPoints,
        // which stores NearestPoint(...).GetSiblingIndex() with no null check, and
        // Simulate walks the parent's children every tick. An empty parent throws out
        // of LevelManager.Start and aborts the spawn loop (IL-read, not seen in game).
        // BuildRaceLineRespawns keeps the maker parent when the race line is too short,
        // and that can be empty, so seat one marker on the start gate, facing its way.
        static void EnsureRespawnMarker(BuildContext ctx)
        {
            var parent = GetGameField(fRespawnPointsParent, "LevelManager.respawnPointsParent", ctx.LevelManager) as Transform;
            if (parent == null)
            {
                parent = NewRespawnParent(ctx);
                SetGameField(fRespawnPointsParent, "LevelManager.respawnPointsParent", ctx.LevelManager, parent);
            }
            if (parent.childCount > 0) return;
            var marker = new GameObject("Respawn_Start");
            marker.transform.SetParent(parent, false);
            marker.transform.SetPositionAndRotation(ctx.SpawnPoint.transform.position, ctx.SpawnPoint.transform.rotation);
            Log.LogWarning("[Respawn] no respawn markers on this map: added one at the start gate so rider spawn cannot throw");
        }

        // The game tags that Snowboarder.UpdateZones acts on (TM 27171580, IL-verified).
        static readonly HashSet<string> ZoneTags = new HashSet<string> {
            "AirStream", "Booster", "Finish", "LaunchPad",
            "Snowflake2", "Snowflake3", "Snowflake5", "SpeedHelper", "TrajAlign" };

        // TM 27171580 stopped finding zones by trigger callbacks. LevelManager.Start
        // hands its serialized `zones` list to Snowboarder.NumberZones, and the rider's
        // overlap query keeps only colliders in that list, on the layers they bring.
        // A custom map's list is empty, so without this nothing registers: no pickups,
        // no finish line, no airstreams or launch pads.
        //
        // Tags come from two places. The importer bakes AirStream/LaunchPad into the
        // bundle, so they are already set here. MakerSnowflake and MakerFinishLine
        // set theirs in Start, which has not run yet at MakerLevelData.Awake time, so
        // those are found by component instead. Only colliders on the tagged object
        // itself count: UpdateZones reads the hit collider's own tag.
        static void RegisterZones(BuildContext ctx, LevelManager levelManager)
        {
            if (levelManager.zones == null) levelManager.zones = new List<Collider>();
            var zones = levelManager.zones;
            var seen = new HashSet<Collider>(zones);
            int added = 0;
            foreach (var root in ctx.Maker.gameObject.scene.GetRootGameObjects())
            {
                foreach (var col in root.GetComponentsInChildren<Collider>(true))
                {
                    var go = col.gameObject;
                    bool zone = ZoneTags.Contains(go.tag)
                        || go.GetComponent<MakerSnowflake>() != null
                        || go.GetComponent<MakerFinishLine>() != null;
                    if (zone && seen.Add(col)) { zones.Add(col); added++; }
                }
            }
            Log.LogInfo($"[Zones] registered {added} zone collider(s) with LevelManager.zones");

            // Same pattern for rails: Start hands `rails` to Rail.Number, which gives
            // each rail its id. Local grinding still finds a rail off the hit collider;
            // the id only goes into the networked rider state (Rail.GetRail), so this
            // is cheap insurance rather than a fix for something seen in game.
            if (levelManager.rails == null) levelManager.rails = new List<Rail>();
            var railSeen = new HashSet<Rail>(levelManager.rails);
            int railsAdded = 0;
            foreach (var root in ctx.Maker.gameObject.scene.GetRootGameObjects())
                foreach (var rail in root.GetComponentsInChildren<Rail>(true))
                    if (railSeen.Add(rail)) { levelManager.rails.Add(rail); railsAdded++; }
            Log.LogInfo($"[Zones] registered {railsAdded} rail(s) with LevelManager.rails");
        }

        // LevelManager.Start calls Snowflake.Initialize (per-player copies, so each
        // rider's grab hides only their own) on the children of `snowflakes`, and
        // toggles that object in freestyle. Our flakes live wherever the map put them,
        // so give the game a real parent and move them under it. Initialize reads the
        // flake's own MeshFilter and MeshRenderer, so a flake without both stays put
        // (an exception there would end LevelManager.Start's loop).
        static void AdoptSnowflakes(BuildContext ctx, LevelManager levelManager)
        {
            var parent = new GameObject("Snowflakes");
            parent.transform.SetParent(ctx.Maker.transform, false);
            int moved = 0, skipped = 0;
            foreach (var root in ctx.Maker.gameObject.scene.GetRootGameObjects())
            {
                foreach (var flake in root.GetComponentsInChildren<Snowflake>(true))
                {
                    if (flake.GetComponent<MeshFilter>() == null || flake.GetComponent<MeshRenderer>() == null)
                    { skipped++; continue; }
                    flake.transform.SetParent(parent.transform, true);
                    moved++;
                }
            }
            SetGameField(fSnowflakes, "LevelManager.snowflakes", levelManager, parent);
            Log.LogInfo($"[Snowflakes] moved {moved} under LevelManager.snowflakes ({skipped} without a mesh left in place)");
        }
    }

    // TM 27171580: LevelManager.Start only runs Snowflake.Initialize in Freestyle,
    // because the built-in courses have no pickups in Race or Time Trials. Without
    // Initialize there are no per-player copies, so Collect finds nothing to hide:
    // the grab pays out and the flake stays on screen. Our maps keep their pickups
    // in every mode, so outside Freestyle we run the same Initialize the game would.
    [HarmonyPatch(typeof(LevelManager), "Start")]
    public class LevelManager_InitSnowflakes
    {
        [HarmonyPostfix]
        public static void Postfix(LevelManager __instance)
        {
            if (string.IsNullOrEmpty(Plugin.LoadedAssetBundle)) return;
            var menu = MenuManager.instance;
            if (menu == null || menu.mode == MenuManager.Mode.Freestyle) return; // the game already did it
            var parent = Traverse.Create(__instance).Field("snowflakes").GetValue<GameObject>();
            // TM 27451643: playerViews (List<PlayerView>) became playerHUDs (List<PlayerHUD>),
            // and Initialize takes IReadOnlyList<PlayerHUD>. A stale name here is silent —
            // Traverse returns null — so say so instead of returning quietly.
            var huds = Traverse.Create(__instance).Field("playerHUDs").GetValue<List<PlayerHUD>>();
            if (parent == null || huds == null)
            {
                Plugin.Log.LogWarning($"[Snowflakes] {menu.mode}: LevelManager.{(parent == null ? "snowflakes" : "playerHUDs")} is null — pickups will not hide when collected");
                return;
            }
            int done = 0;
            foreach (var flake in parent.GetComponentsInChildren<Snowflake>(true))
            {
                try { flake.Initialize(huds); done++; }
                catch (Exception e) { Plugin.Log.LogWarning($"[Snowflakes] Initialize failed on {flake.name}: {e.Message}"); }
            }
            Plugin.Log.LogInfo($"[Snowflakes] {menu.mode}: initialized {done} pickup(s) for {huds.Count} player HUD(s), so collecting one hides it");
        }
    }
}
