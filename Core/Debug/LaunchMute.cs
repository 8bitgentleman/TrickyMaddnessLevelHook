using System;
using System.Collections;
using System.Linq;
using UnityEngine;

namespace TrickyMaddnessLevelHook
{
    // --tm-mute: silence the game for unattended test runs (AI harness, perf
    // sweeps) without touching the player's saved volume. A launch flag for the
    // same reason as --tm-pin (§25): a config key would outlive the session and
    // the next ordinary launch would come up silent with no visible cause.
    //
    // TM's audio is Wwise, not Unity's AudioListener, and its options menu drives
    // the global "MasterVolume" RTPC (OptionsMenu.OnMasterVolumeChange, value/10,
    // so 0..1). SettingsManager re-applies the saved value when settings load, so
    // one write is not enough; it is re-asserted every second. Reached by
    // reflection so the Hook takes no compile-time reference on the Wwise API.
    // Radio Big plays from its own process and is not covered.
    public partial class Plugin
    {
        static bool LaunchMuteRequested()
        {
            try { return Environment.GetCommandLineArgs().Contains("--tm-mute"); }
            catch { return false; }
        }

        IEnumerator LaunchMuteLoop()
        {
            var ak = Type.GetType("AkSoundEngine, AK.Wwise.Unity.API");
            var set = ak?.GetMethod("SetRTPCValue", new[] { typeof(string), typeof(float) });
            if (set == null)
            {
                Log.LogWarning("[Mute] --tm-mute: AkSoundEngine.SetRTPCValue(string,float) not found — game audio stays on");
                yield break;
            }
            Log.LogWarning("[Mute] --tm-mute: holding Wwise MasterVolume at 0 for this session");
            var args = new object[] { "MasterVolume", 0f };
            var wait = new WaitForSecondsRealtime(1f);
            while (true)
            {
                try { set.Invoke(null, args); } catch { }
                yield return wait;
            }
        }
    }
}
