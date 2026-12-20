using JetBrains.Annotations;
using HarmonyLib;
using Verse;

namespace Axle;

[StaticConstructorOnStartup]
[UsedImplicitly]
public class Axle {
    static Axle() {
        var harmony = new Harmony("vortex.axle");
        harmony.PatchAll(typeof(Axle).Assembly);
    }
}