using System.Collections;
using UnityEngine;

namespace TrickyMaddnessLevelHook
{
    // Every coroutine the Hook starts runs here, never on the Plugin component.
    // TM destroys BepInEx's manager GameObject (which the Plugin lives on) on a
    // scene change unless BepInEx.cfg sets [Chainloader] HideManagerGameObject =
    // true, and BepInEx's default is false. A coroutine on a destroyed object just
    // stops, with no exception and no log line: confirmed 2026-12-16 in CrossOver,
    // where [Debug] AutoLoadMap never fired under the default config. The
    // load watchdog, skybox fix, telemetry and rail probe had the same exposure.
    internal sealed class CoroutineHost : MonoBehaviour
    {
        static CoroutineHost _inst;

        internal static void Create()
        {
            if (_inst != null) return;
            var go = new GameObject("TrickyMaddnessLevelHook.Coroutines");
            DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideAndDontSave;
            _inst = go.AddComponent<CoroutineHost>();
        }

        // Null only if Create never ran (or something destroyed the host anyway);
        // callers treat that the same as the old `Instance != null` gate.
        internal static Coroutine Run(IEnumerator routine)
        {
            return _inst != null ? _inst.StartCoroutine(routine) : null;
        }
    }
}
