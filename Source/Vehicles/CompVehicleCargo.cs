using JetBrains.Annotations;
using System.Text;
using UnityEngine;
using RimWorld;
using Verse;
using Verse.AI;
using Verse.Sound;

namespace Axle.Vehicles;

[UsedImplicitly]
// ReSharper disable once InconsistentNaming
public class CompProperties_VehicleCargo : CompProperties {
    [UsedImplicitly]
    public readonly List<CargoBayProperties> bays = [];

    [UsedImplicitly]
    public SoundDef? pawnLoadedSound;

    [UsedImplicitly]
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

            // Each bay is the slice of the hold its kind accepts, so two of one kind would claim the same things.
            if (!kinds.Add(bay.kind)) {
                yield return "vehicle cargo has more than one " + bay.kind + " bay";
            }

            if (bay is { kind: CargoBayKind.Crew, seats: <= 0 }) {
                yield return "vehicle crew bay '" + bay.key + "' has no seats";
            } else if (bay is { kind: CargoBayKind.Cargo, massCapacity: <= 0f }) {
                yield return "vehicle cargo bay '" + bay.key + "' has no capacity";
            }
        }
    }
}

/// <summary>
/// Owns a vehicle's hold, with one <see cref="CargoBay"/> per bay the def declares. Being the holder itself
/// is deliberate: contents then report a ThingComp as their parent holder, which vanilla's "select the
/// container" gizmo keys off.
/// </summary>
[UsedImplicitly]
public class CompVehicleCargo : ThingComp, IThingHolder, IThingHolderEvents<Thing> {
    public VehicleHold hold;

    public List<CargoBay> bays = [];

    /// <summary>What the player asked for but is not aboard yet, in vanilla's transferable form.</summary>
    public List<TransferableOneWay> toLoad = [];

    private bool notifiedCantLoadMore;

    public CompVehicleCargo() {
        hold = new VehicleHold(this);
    }

    private CompProperties_VehicleCargo Props => (CompProperties_VehicleCargo)props;

    public IEnumerable<Thing> WantedThings {
        get {
            foreach (var transferable in toLoad) {
                if (transferable.CountToTransfer <= 0) {
                    continue;
                }

                foreach (var thing in transferable.things) {
                    if (CanLoad(thing)) {
                        yield return thing;
                    }
                }
            }
        }
    }

    public bool AnythingLeftToLoad => WantedThings.Any();

    /// <summary>
    /// Whether this belongs in a load order's candidate list. Forbidden items count, so the player can see
    /// what is there and why it cannot be taken.
    /// </summary>
    public bool AcceptsForLoad(Thing thing) {
        return thing is { Spawned: true, Destroyed: false } and not Pawn && Accepts(thing);
    }

    /// <summary>
    /// Whether a hauler may actually bring this. The dialog, "anything left to load" and the work giver all
    /// ask this one rule, so they agree on what the order covers.
    /// </summary>
    public bool CanLoad(Thing thing) => AcceptsForLoad(thing) && !thing.IsForbidden(Faction.OfPlayer);

    /// <summary>
    /// Whether a load order is outstanding. Distinct from <see cref="AnythingLeftToLoad"/>: a plan can be
    /// outstanding while nothing in it is fetchable, and the player must be able to cancel that.
    /// </summary>
    public bool HasLoadOrder {
        get {
            foreach (var transferable in toLoad) {
                if (transferable.CountToTransfer > 0) {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>Cancels fetching, not unloading: whatever is already aboard stays aboard.</summary>
    public void CancelLoad() {
        toLoad.Clear();
        notifiedCantLoadMore = false;

        // Same way vanilla's contents tab stops haulers mid-trip.
        var pawns = parent.Map.mapPawns.AllPawnsSpawned;
        foreach (var pawn in pawns) {
            if (pawn.CurJobDef == JobDefOf.HaulToContainer
                && pawn.jobs.curDriver is JobDriver_HaulToContainer driver
                && driver.Container == parent) {
                pawn.jobs.EndCurrentJob(JobCondition.InterruptForced);
            }
        }
    }

    /// <summary>Kilograms the cargo bay could still take, counting only what is aboard.</summary>
    public float FreeCargoMass {
        get {
            var bay = Bay(CargoBayKind.Cargo);
            return bay == null ? 0f : bay.Props.massCapacity - bay.MassUsage;
        }
    }

    public override void Initialize(CompProperties newProps) {
        base.Initialize(newProps);

        bays = [];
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

    public int AcceptableCount(Thing thing) {
        foreach (var bay in bays) {
            if (bay.Accepts(thing)) {
                return bay.AcceptableCount(thing);
            }
        }

        return 0;
    }

    public ThingOwner GetDirectlyHeldThings() => hold;

    public void GetChildHolders(List<IThingHolder> outChildren) {
        ThingOwnerUtility.AppendThingHoldersFromThings(outChildren, hold);
    }

    public void AddToTheToLoadList(TransferableOneWay transferable, int count) {
        if (!transferable.HasAnyThing || count <= 0) return;

        // A freshly written order deserves its own chance to report that it cannot be fulfilled.
        notifiedCantLoadMore = false;

        var existing = TransferableUtility.TransferableMatching(transferable.AnyThing, toLoad,
            TransferAsOneMode.PodsOrCaravanPacking);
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

    private void SubtractFromToLoadList(Thing thing, int count) {
        var existing = TransferableUtility.TransferableMatching(thing, toLoad, TransferAsOneMode.PodsOrCaravanPacking);
        if (existing is not { CountToTransfer: > 0 }) {
            return;
        }

        existing.AdjustBy(-Mathf.Min(existing.CountToTransfer, count));
    }

    /// <summary>One way out of the hold, so every caller keeps ownership straight and plays the same exit sound.</summary>
    public void Drop(Thing thing, int count) {
        // Riders leave beside the vehicle: while it is driving its cells are not blocked, so an unqualified
        // Near drop would put a departing pawn under the hull. TryDrop then keeps it in the hold if nothing fits.
        var hull = parent.OccupiedRect();
        hold.TryDrop(thing, parent.Position, parent.Map, ThingPlaceMode.Near, count, out _, null,
            cell => !hull.Contains(cell));
    }

    /// <summary>
    /// Called by the hold for every arrival. Plan upkeep must hang off this, not off CargoBay.TryAdd, or
    /// hauled goods would never leave the "to load" list and a hauler would chase them forever.
    /// </summary>
    public void Notify_ItemAdded(Thing item) {
        if (parent.Spawned && item is Pawn && Props.pawnLoadedSound != null) {
            Props.pawnLoadedSound.PlayOneShot(new TargetInfo(parent.Position, parent.Map));
        }

        // Progress was made, so a later stall deserves telling again.
        notifiedCantLoadMore = false;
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
        // Deep load replaces the instance, which is why the bays read the hold through this comp every time.
        Scribe_Deep.Look(ref hold, "hold", this);
        Scribe_Collections.Look(ref toLoad, "toLoad", LookMode.Deep);
        Scribe_Values.Look(ref notifiedCantLoadMore, "notifiedCantLoadMore", defaultValue: false);

        if (Scribe.mode != LoadSaveMode.PostLoadInit) {
            return;
        }

        // Scribing a collection hands back no list at all when there was nothing in it.
        toLoad ??= [];
    }

    /// <remarks>
    /// A held pawn is still ticked; with no job it runs its think tree and JobGiver_IdleWhileDespawned hands
    /// it a job whose report string is an error. Running after hold.DoTick means that fallback never survives
    /// the tick, and this comp runs before CompVehicleWorldTravel, so a rider is employed before departure.
    /// </remarks>
    private void EnsureRidersAreRiding() {
        for (var i = 0; i < hold.Count; i++) {
            if (hold[i] is not Pawn rider || rider.InMentalState) {
                continue;
            }

            if (rider.jobs.curJob?.def != AxleJobDefOf.Axle_RidingVehicle) {
                rider.jobs.StartJob(JobMaker.MakeJob(AxleJobDefOf.Axle_RidingVehicle), JobCondition.InterruptForced);
            }
        }
    }

    public override void CompTick() {
        hold.DoTick();

        // Riding is a property of being in the hold, so it is maintained here rather than at every entry
        // point, which also keeps the boarding job from replacing itself inside its own toil.
        EnsureRidersAreRiding();

        // Same cadence and shape as vanilla's transporter: every 60 ticks, when an order is outstanding but
        // nothing in it can be fetched, say so once.
        if (!parent.IsHashIntervalTick(60) || !parent.Spawned || notifiedCantLoadMore || !HasLoadOrder ||
            AnythingLeftToLoad) {
            return;
        }

        notifiedCantLoadMore = true;
        Messages.Message("Axle_CannotFinishLoading".Translate(parent.LabelShort, CannotLoadReason()), parent,
            MessageTypeDefOf.CautionInput);
    }

    private string CannotLoadReason() {
        foreach (var transferable in toLoad) {
            if (transferable.CountToTransfer <= 0) {
                continue;
            }

            foreach (var thing in transferable.things) {
                if (!CanLoad(thing) && thing is { Spawned: true, Destroyed: false }) {
                    return "Axle_LoadForbidden".Translate(thing.LabelNoCount);
                }
            }
        }

        return "Axle_LoadOrderStale".Translate();
    }

    public override void PostDeSpawn(Map map, DestroyMode mode = DestroyMode.Vanish) {
        base.PostDeSpawn(map, mode);

        // A vehicle that is replaced (minified, say) keeps its contents; anything else drops them rather
        // than taking riders with it.
        if (mode == DestroyMode.WillReplace) return;

        hold.TryDropAll(parent.Position, map, ThingPlaceMode.Near);
    }

    public override string CompInspectStringExtra() {
        var text = new StringBuilder();
        foreach (var bay in bays) {
            if (text.Length > 0) {
                text.AppendLine();
            }

            text.Append("Axle_BayLine".Translate(bay.Label.CapitalizeFirst(), bay.Usage));
        }

        return text.ToString();
    }
}