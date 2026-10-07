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

/// <summary>One bay, as declared by the vehicle def.</summary>
public class CargoBayProperties {
    /// <summary>Stable id, used by code to pick a bay out of the vehicle's list.</summary>
    public string key = "";

    public string label = "";

    public CargoBayKind kind;

    /// <summary>Head count, for <see cref="CargoBayKind.Crew"/>.</summary>
    public int seats;

    /// <summary>Kilograms, for <see cref="CargoBayKind.Cargo"/>.</summary>
    public float massCapacity;
}

/// <summary>
/// One hold's admission rules, plus the slice of the vehicle's hold those rules describe. A bay owns no
/// storage of its own: the hold belongs to <see cref="CompVehicleCargo"/>, which is what makes a rider's
/// parent holder a ThingComp and therefore lets vanilla offer its "select the container" gizmo. Which
/// slice belongs to a bay falls out of what it accepts, so bays must not overlap - see
/// CompVehicleCargo's ConfigErrors.
/// </summary>
public class CargoBay(CompVehicleCargo cargo, CargoBayProperties props) {
    /// <summary>
    /// A gram of slack when comparing against capacity: a load that is exactly full must not be refused
    /// because summing float masses drifted a hair over the limit.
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

    /// <summary>Loaded mass in kg, for a cargo bay.</summary>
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
        ? Count + " / " + props.seats
        : MassUsage.ToString("F0") + " / " + props.massCapacity.ToString("F0") + " kg";

    public bool Accepts(Thing? thing) => thing != null && props.kind switch {
        CargoBayKind.Crew => thing is Pawn,
        CargoBayKind.Cargo => thing is not Pawn,
        _ => false,
    };

    public AcceptanceReport CanAccept(Thing thing) {
        if (!Accepts(thing)) {
            return thing.LabelShort + " does not belong in the " + props.label + ".";
        }

        return AcceptableCount(thing) > 0 ? AcceptanceReport.WasAccepted : "The " + props.label + " is full.";
    }

    /// <summary>
    /// How many more of <paramref name="thing"/> this bay's capacity allows, ignoring stack limits (the
    /// hold applies those). Shared with the hold so the card the player is shown and the amount a hauler is
    /// sent to fetch cannot disagree. Null-safe because vanilla asks a container whether it can take a
    /// thing that may be null - the carried thing of a pawn who is not carrying anything.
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
    /// Takes ownership of <paramref name="thing"/>, or explains why it cannot. Deliberately does not
    /// pre-check whether something already owns it: a thing held inside another container cannot be
    /// selected in the UI, so that state is unreachable from an order, and <see cref="ThingOwner.TryAdd(Thing, bool)"/> 
    /// is the authority on it anyway.
    /// </summary>
    public AcceptanceReport TryAdd(Thing thing) {
        var report = CanAccept(thing);
        if (!report.Accepted) {
            return report;
        }

        // Despawning is also what hands the thing over: a spawned thing is owned by the map until then.
        // Unlike vanilla transporters this does not re-select afterwards - a rider is off the map, so a
        // selection would leave the inspect pane pointing at something the player cannot see or reach.
        if (thing.Spawned) {
            thing.DeSpawnOrDeselect();
        }

        if (!cargo.hold.TryAdd(thing)) {
            return thing.LabelShort + " is already inside another container.";
        }

        // Riders stay on the colonist bar, so vanilla asks them what they are doing; without a job of their
        // own the think tree hands them IdleWhileDespawned, whose driver logs an error about exactly that.
        if (thing is Pawn rider) {
            rider.jobs.StartJob(JobMaker.MakeJob(AxleJobDefOf.Axle_RidingVehicle), JobCondition.InterruptForced);
        }

        return AcceptanceReport.WasAccepted;
    }

    /// <summary>
    /// Puts this bay's contents back on the map beside the vehicle. A stopped vehicle has its own cells
    /// blocked, so the drops land outside its footprint without any special casing here.
    /// </summary>
    public void EjectAll() {
        // Snapshot first: dropping mutates the hold that Contents walks.
        var ejecting = new List<Thing>(Contents);
        foreach (var thing in ejecting) {
            cargo.Drop(thing, thing.stackCount);
        }
    }
}