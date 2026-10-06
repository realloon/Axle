using System.Collections.Generic;
using System.Text;
using JetBrains.Annotations;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace Axle.Vehicles;

[UsedImplicitly]
public class CompProperties_VehicleCargo : CompProperties {
    public List<CargoBayProperties> bays = new();

    /// <summary>Played when a person climbs in. Same two sounds vanilla's transporters use.</summary>
    public SoundDef? pawnLoadedSound;

    /// <summary>Played when a person gets out.</summary>
    public SoundDef? pawnExitSound;

    public CompProperties_VehicleCargo() {
        compClass = typeof(CompVehicleCargo);
    }

    public override IEnumerable<string> ConfigErrors(ThingDef parentDef) {
        foreach (var error in base.ConfigErrors(parentDef)) {
            yield return error;
        }

        if (bays.Count == 0) {
            yield return "vehicle cargo has no bays";
        }

        var keys = new HashSet<string>();
        var kinds = new HashSet<CargoBayKind>();
        foreach (var bay in bays) {
            if (bay.key.NullOrEmpty()) {
                yield return "vehicle cargo has a bay without a key";
            } else if (!keys.Add(bay.key)) {
                yield return "vehicle cargo has more than one bay keyed '" + bay.key + "'";
            }

            if (bay.label.NullOrEmpty()) {
                yield return "vehicle cargo bay '" + bay.key + "' has no label";
            }

            // Each bay is the slice of the hold its kind accepts, so two bays of one kind would both
            // claim the same things.
            if (!kinds.Add(bay.kind)) {
                yield return "vehicle cargo has more than one " + bay.kind + " bay";
            }

            if (bay.kind == CargoBayKind.Crew && bay.seats <= 0) {
                yield return "vehicle crew bay '" + bay.key + "' has no seats";
            }

            if (bay.kind == CargoBayKind.Cargo && bay.massCapacity <= 0f) {
                yield return "vehicle cargo bay '" + bay.key + "' has no capacity";
            }
        }
    }
}

/// <summary>
/// Owns a vehicle's hold, with one <see cref="CargoBay"/> per bay the def declares to describe it. Being
/// the holder itself is deliberate: it makes everything inside report a ThingComp as its parent holder,
/// which is what vanilla's "select the container" gizmo keys off, so a rider can point back at its
/// vehicle. Data only - who may climb in is CompVehicleBoarding, and the contents are drawn by
/// ITab_VehicleCargo.
/// </summary>
[UsedImplicitly]
public class CompVehicleCargo : ThingComp, IThingHolder, IThingHolderEvents<Thing> {
    public VehicleHold hold;

    public List<CargoBay> bays = new();

    /// <summary>
    /// What the player asked for but that is not aboard yet, in vanilla's transferable form. It is the
    /// contents tab's "to load" column, the Load dialog's starting counts, and what the hauling work giver
    /// reads to know what to send pawns after.
    /// </summary>
    public List<TransferableOneWay> toLoad = new();

    public CompVehicleCargo() {
        hold = new VehicleHold(this);
    }

    public CompProperties_VehicleCargo Props => (CompProperties_VehicleCargo)props;

    /// <summary>The next thing a hauler should fetch, or null once the plan is fulfilled.</summary>
    public Thing? FirstThingLeftToLoad {
        get {
            foreach (var transferable in toLoad) {
                if (transferable.CountToTransfer <= 0) {
                    continue;
                }

                foreach (var thing in transferable.things) {
                    if (thing is { Spawned: true, Destroyed: false } && !thing.IsForbidden(Faction.OfPlayer)) {
                        return thing;
                    }
                }
            }

            return null;
        }
    }

    public bool AnythingLeftToLoad => FirstThingLeftToLoad != null;

    /// <summary>
    /// Kilograms the cargo bay could still take, counting only what is aboard. The Load dialog subtracts
    /// its own pending selection from this, so the figure the player watches already accounts for what they
    /// have just picked.
    /// </summary>
    public float FreeCargoMass {
        get {
            var bay = Bay(CargoBayKind.Cargo);
            return bay == null ? 0f : bay.Props.massCapacity - bay.MassUsage;
        }
    }

    public override void Initialize(CompProperties newProps) {
        base.Initialize(newProps);

        bays = new List<CargoBay>();
        foreach (var bayProps in Props.bays) {
            bays.Add(new CargoBay(this, bayProps));
        }
    }

    /// <summary>Whether any bay would take this at all - the filter the Load dialog lists items by.</summary>
    public bool Accepts(Thing thing) {
        foreach (var bay in bays) {
            if (bay.Accepts(thing)) {
                return true;
            }
        }

        return false;
    }

    /// <summary>How many more of this the accepting bay's capacity allows. Zero when no bay takes it.</summary>
    public int AcceptableCount(Thing thing) {
        foreach (var bay in bays) {
            if (bay.Accepts(thing)) {
                return bay.AcceptableCount(thing);
            }
        }

        return 0;
    }

    public ThingOwner GetDirectlyHeldThings() {
        return hold;
    }

    public void GetChildHolders(List<IThingHolder> outChildren) {
        ThingOwnerUtility.AppendThingHoldersFromThings(outChildren, hold);
    }

    public void AddToTheToLoadList(TransferableOneWay transferable, int count) {
        if (!transferable.HasAnyThing || count <= 0) {
            return;
        }

        var existing = TransferableUtility.TransferableMatching(transferable.AnyThing, toLoad, TransferAsOneMode.PodsOrCaravanPacking);
        if (existing != null) {
            foreach (var thing in transferable.things) {
                if (!existing.things.Contains(thing)) {
                    existing.things.Add(thing);
                }
            }

            if (existing.CanAdjustBy(count).Accepted) {
                existing.AdjustBy(count);
            }

            return;
        }

        var added = new TransferableOneWay();
        toLoad.Add(added);
        added.things.AddRange(transferable.things);
        added.AdjustTo(count);
    }

    /// <summary>Records that <paramref name="count"/> of a wanted thing arrived, and reports the remainder dropped from the plan.</summary>
    public int SubtractFromToLoadList(Thing thing, int count) {
        var existing = TransferableUtility.TransferableMatching(thing, toLoad, TransferAsOneMode.PodsOrCaravanPacking);
        if (existing == null || existing.CountToTransfer <= 0) {
            return 0;
        }

        var subtracted = Mathf.Min(existing.CountToTransfer, count);
        existing.AdjustBy(-subtracted);
        return subtracted;
    }

    /// <summary>
    /// Takes things out of the hold the way vanilla's contents tab does. One implementation so every way
    /// out - the tab's remove button and the disembark order - keeps ownership straight and plays the
    /// same exit sound.
    /// </summary>
    public void Drop(Thing thing, int count) {
        // Riders leave beside the vehicle, never in its own cells: while it is driving those cells are not
        // blocked, so an unqualified Near drop would put a departing pawn under the hull. TryDrop leaves
        // the thing in the hold - and re-merges a partial split - when nowhere outside the hull will take it.
        var hull = parent.OccupiedRect();
        hold.TryDrop(thing, parent.Position, parent.Map, ThingPlaceMode.Near, count, out _, null, cell => !hull.Contains(cell));
    }

    /// <summary>
    /// Called by the hold for every arrival, whichever path put it here - our boarding order or vanilla's
    /// hauling toil. Keeping the plan in step has to hang off this rather than off CargoBay.TryAdd, or
    /// hauled goods would never leave the "to load" list and a hauler would be sent after them forever.
    /// </summary>
    public void Notify_ItemAdded(Thing item) {
        if (parent.Spawned && item is Pawn && Props.pawnLoadedSound != null) {
            Props.pawnLoadedSound.PlayOneShot(new TargetInfo(parent.Position, parent.Map));
        }

        SubtractFromToLoadList(item, item.stackCount);
    }

    public void Notify_ItemRemoved(Thing item) {
        if (parent.Spawned && item is Pawn && Props.pawnExitSound != null) {
            Props.pawnExitSound.PlayOneShot(new TargetInfo(parent.Position, parent.Map));
        }
    }

    public CargoBay? Bay(string key) {
        foreach (var bay in bays) {
            if (bay.Key == key) {
                return bay;
            }
        }

        return null;
    }

    public CargoBay? Bay(CargoBayKind kind) {
        foreach (var bay in bays) {
            if (bay.Props.kind == kind) {
                return bay;
            }
        }

        return null;
    }

    public override void PostExposeData() {
        // Deep load replaces the instance, which is why the bays read it through this comp every time
        // instead of holding on to it.
        Scribe_Deep.Look(ref hold, "hold", this);
        Scribe_Collections.Look(ref toLoad, "toLoad", LookMode.Deep);

        if (Scribe.mode != LoadSaveMode.PostLoadInit) {
            return;
        }

        toLoad ??= new List<TransferableOneWay>();
        toLoad.RemoveWhere(t => t == null || !t.HasAnyThing);
    }

    public override void CompTick() {
        hold.DoTick();
    }

    public override void PostDeSpawn(Map map, DestroyMode mode = DestroyMode.Vanish) {
        base.PostDeSpawn(map, mode);

        // A vehicle that is replaced (held as a minified item, say) keeps its contents; anything else is
        // gone, and riding pawns must not go with it.
        if (mode == DestroyMode.WillReplace) {
            return;
        }

        hold.TryDropAll(parent.Position, map, ThingPlaceMode.Near);
    }

    public override string CompInspectStringExtra() {
        var text = new StringBuilder();
        foreach (var bay in bays) {
            if (text.Length > 0) {
                text.AppendLine();
            }

            text.Append(bay.Label.CapitalizeFirst()).Append(": ").Append(bay.Usage);
        }

        return text.ToString();
    }
}
