using RimWorld;
using Verse;

namespace Axle.Vehicles;

public enum CargoBayKind {
    Crew,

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

    public string Usage => props.kind == CargoBayKind.Crew
        ? "Axle_CrewUsage".Translate(Count.Named("USED"), props.seats.Named("CAPACITY"))
        : "Axle_CargoUsage".Translate(MassUsage.ToString("F0").Named("USED"),
            props.massCapacity.ToString("F0").Named("CAPACITY"));

    public bool Accepts(Thing? thing) => thing != null && props.kind switch {
        CargoBayKind.Crew => thing is Pawn,
        CargoBayKind.Cargo => thing is not Pawn,
        _ => false,
    };

    public AcceptanceReport CanAccept(Thing thing) {
        if (!Accepts(thing)) {
            return "Axle_WrongBay".Translate(thing.LabelShort.Named("THING"), props.label.Named("BAY"));
        }

        return AcceptableCount(thing) > 0
            ? AcceptanceReport.WasAccepted
            : "Axle_BayFull".Translate(props.label.Named("BAY"));
    }

    public int AcceptableCount(Thing thing) {
        if (!Accepts(thing)) {
            return 0;
        }

        if (props.kind == CargoBayKind.Crew) {
            return Math.Max(0, props.seats - Count);
        }

        var each = thing.GetStatValue(StatDefOf.Mass);
        if (each <= 0f) {
            return thing.stackCount;
        }

        var room = props.massCapacity - MassUsage + MassSlack;
        return Math.Clamp((int)MathF.Floor(room / each), 0, thing.stackCount);
    }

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
            return "Axle_AlreadyContained".Translate(thing.LabelShort.Named("THING"));
        }

        return AcceptanceReport.WasAccepted;
    }

    public void EjectAll() {
        // Snapshot first: dropping mutates the hold that Contents walks.
        List<Thing> ejecting = [.. Contents];
        foreach (var thing in ejecting) {
            cargo.Drop(thing, thing.stackCount);
        }
    }
}