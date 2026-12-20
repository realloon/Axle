using RimWorld;
using Verse;
using Axle.Vehicles;

namespace Axle.World;

public static class VehicleTradeUtility {
    public static VehicleWorldObject? VehicleCarrying(Pawn pawn) => pawn.ParentHolder is CompVehicleCargo cargo
        ? cargo.parent.ParentHolder as VehicleWorldObject
        : null;

    public static CargoBay? BayCarrying(Pawn pawn) => VehicleCarrying(pawn)?.Cargo.Bay(CargoBayKind.Cargo);

    public static Pawn? FindNegotiator(Vehicle vehicle) {
        var crew = vehicle.GetComp<CompVehicleCargo>()?.Bay(CargoBayKind.Crew);
        if (crew == null) {
            return null;
        }

        Pawn? best = null;
        var bestLevel = -1;
        foreach (var held in crew.Contents) {
            // Animals ride too and have no skills to speak with.
            if (held is not Pawn { Dead: false } pawn || pawn.skills == null) continue;

            var social = pawn.skills.GetSkill(SkillDefOf.Social);
            if (social.TotallyDisabled || social.Level <= bestLevel) continue;

            best = pawn;
            bestLevel = social.Level;
        }

        return best;
    }

    public static bool HasNegotiator(Vehicle vehicle) => FindNegotiator(vehicle) != null;
}