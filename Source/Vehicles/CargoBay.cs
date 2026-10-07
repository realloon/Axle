using UnityEngine;
using RimWorld;
using Verse;
using Verse.AI;

namespace Axle.Vehicles;

/// <summary>What a bay holds, which is also what its capacity is counted in.</summary>
public enum CargoBayKind {
    /// <summary>People, limited by a head count.</summary>
    Crew,

    /// <summary>Anything that is not a person, limited by mass in kg.</summary>
    Cargo,
}

public class CargoBayProperties {
    public string key = "";

    public string label = "";

    public CargoBayKind kind;

    public int seats;

    public float massCapacity;
}

/// <summary>
/// One hold's admission rules, plus the slice of the vehicle's hold they describe. A bay owns no storage of
/// its own - the hold belongs to <see cref="CompVehicleCargo"/> - so bays must not accept overlapping things.
/// </summary>
public class CargoBay(CompVehicleCargo cargo, CargoBayProperties props) {
    /// <summary>
    /// A gram of slack when comparing against capacity, so float drift cannot refuse an exactly full load.
    /// </summary>
    private const float MassSlack = 0.001f;

    public CargoBayProperties Props => props;

    public string Key => props.key;

    public string Label => props.label;

    public IEnumerable<Thing> Contents {
        get {
            foreach (var thing in cargo.hold) {
                if (Accepts(thing)) {
                    yield return thing;
                }
            }
        }
    }

    public int Count {
        get {
            var count = 0;
            foreach (var thing in cargo.hold) {
                if (Accepts(thing)) {
                    count++;
                }
            }

            return count;
        }
    }

    public float MassUsage {
        get {
            var mass = 0f;
            foreach (var thing in cargo.hold) {
                if (Accepts(thing)) {
                    mass += thing.GetStatValue(StatDefOf.Mass) * thing.stackCount;
                }
            }

            return mass;
        }
    }

    /// <summary>Used versus capacity, in this bay's own unit.</summary>
    public string Usage => props.kind == CargoBayKind.Crew
        ? "Axle_CrewUsage".Translate(Count, props.seats)
        : "Axle_CargoUsage".Translate(MassUsage.ToString("F0"), props.massCapacity.ToString("F0"));

    public bool Accepts(Thing? thing) => thing != null && props.kind switch {
        CargoBayKind.Crew => thing is Pawn,
        CargoBayKind.Cargo => thing is not Pawn,
        _ => false,
    };

    public AcceptanceReport CanAccept(Thing thing) {
        if (!Accepts(thing)) {
            return "Axle_WrongBay".Translate(thing.LabelShort, props.label);
        }

        return AcceptableCount(thing) > 0
            ? AcceptanceReport.WasAccepted
            : "Axle_BayFull".Translate(props.label);
    }

    /// <summary>
    /// How many more of <paramref name="thing"/> this bay allows, ignoring stack limits (the hold applies
    /// those). Shared with the hold so the card shown and the hauler's target cannot disagree; null-safe
    /// because vanilla asks a container whether it can take a thing that may be null.
    /// </summary>
    public int AcceptableCount(Thing thing) {
        if (!Accepts(thing)) {
            return 0;
        }

        if (props.kind == CargoBayKind.Crew) {
            return Mathf.Max(0, props.seats - Count);
        }

        var each = thing.GetStatValue(StatDefOf.Mass);
        if (each <= 0f) {
            return thing.stackCount;
        }

        var room = props.massCapacity - MassUsage + MassSlack;
        return Mathf.Clamp(Mathf.FloorToInt(room / each), 0, thing.stackCount);
    }

    /// <summary>
    /// Takes ownership of <paramref name="thing"/>, or explains why it cannot. Deliberately does not pre-check
    /// whether something already owns it: ThingOwner.TryAdd is the authority, and an owned thing cannot be
    /// selected in the UI, so that state is unreachable from an order.
    /// </summary>
    public AcceptanceReport TryAdd(Thing thing) {
        var report = CanAccept(thing);
        if (!report.Accepted) {
            return report;
        }

        // Despawning is also what hands the thing over: until then it is owned by the map. Unlike vanilla
        // transporters there is no re-select afterwards - a rider is off the map.
        if (thing.Spawned) {
            thing.DeSpawnOrDeselect();
        }

        if (!cargo.hold.TryAdd(thing)) {
            return "Axle_AlreadyContained".Translate(thing.LabelShort);
        }

        return AcceptanceReport.WasAccepted;
    }

    public void EjectAll() {
        // Snapshot first: dropping mutates the hold that Contents walks.
        var ejecting = new List<Thing>(Contents);
        foreach (var thing in ejecting) {
            cargo.Drop(thing, thing.stackCount);
        }
    }
}