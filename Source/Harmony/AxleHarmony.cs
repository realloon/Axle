using HarmonyLib;
using Verse;

namespace Axle;

[StaticConstructorOnStartup]
public static class AxleHarmony
{
    static AxleHarmony()
    {
        Harmony harmony = new Harmony("vortex.axle");
        harmony.PatchAll();
        Log.Message("[Axle] Harmony patches applied.");
    }
}
