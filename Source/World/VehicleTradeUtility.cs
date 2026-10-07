using RimWorld;
using Verse;
using Axle.Vehicles;

namespace Axle.World;

/// <summary>
/// Finds the player's side of a trade when that player is a vehicle rather than a caravan.
/// </summary>
/// <remarks>
/// Vanilla's world-map trade (Settlement_TraderTracker, reached through Settlement) is written entirely
/// against a Caravan and dereferences the negotiator's one without checking, so a crew member riding inside a
/// vehicle would crash it. Everything the deal wants from the player's side is looked up through the
/// negotiator, so the vehicle is found the same way: negotiator, then the hold they are in, then the vehicle,
/// then the world object holding it.
/// </remarks>
public static class VehicleTradeUtility {
    /// <summary>The vehicle a pawn is riding in, or null when they are not aboard one.</summary>
    public static VehicleWorldObject? VehicleCarrying(Pawn pawn) =>
        pawn.ParentHolder is CompVehicleCargo cargo ? cargo.parent.ParentHolder as VehicleWorldObject : null;

    /// <summary>The cargo bay of the vehicle a pawn is riding in, or null.</summary>
    public static CargoBay? BayCarrying(Pawn pawn) => VehicleCarrying(pawn)?.Cargo.Bay(CargoBayKind.Cargo);

    /// <summary>
    /// The crew member who speaks for the vehicle: the best Social skill among them, and nobody at all when
    /// their Social is disabled - the same thing vanilla asks of a caravan's negotiator. Asked of the vehicle
    /// itself rather than its world object, because the same question comes up before departure.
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