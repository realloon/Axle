using RimWorld;
using Verse;
using Axle.Vehicles;

namespace Axle.World;

/// <remarks>
/// Vanilla's world-map trade (Settlement_TraderTracker) is written entirely against Caravan and dereferences
/// the negotiator's one without checking, so a crew member riding inside a vehicle would crash it.
/// </remarks>
public static class VehicleTradeUtility {
    public static VehicleWorldObject? VehicleCarrying(Pawn pawn) =>
        pawn.ParentHolder is CompVehicleCargo cargo ? cargo.parent.ParentHolder as VehicleWorldObject : null;

    public static CargoBay? BayCarrying(Pawn pawn) => VehicleCarrying(pawn)?.Cargo.Bay(CargoBayKind.Cargo);

    /// <summary>
    /// The best Social skill among the crew, or null when Social is disabled - what vanilla asks of a
    /// caravan's negotiator.
    /// </summary>
    public static Pawn? FindNegotiator(Vehicle vehicle) {
        var crew = vehicle.GetComp<CompVehicleCargo>()?.Bay(CargoBayKind.Crew);
        if (crew == null) {
            return null;
        }

        Pawn? best = null;
        var bestLevel = -1;
        foreach (var held in crew.Contents) {
            // Animals ride too and have no skills to speak with.
            if (held is not Pawn { Dead: false } pawn || pawn.skills == null) {
                continue;
            }

            var social = pawn.skills.GetSkill(SkillDefOf.Social);
            if (social.TotallyDisabled || social.Level <= bestLevel) {
                continue;
            }

            best = pawn;
            bestLevel = social.Level;
        }

        return best;
    }

    public static bool HasNegotiator(Vehicle vehicle) => FindNegotiator(vehicle) != null;
}