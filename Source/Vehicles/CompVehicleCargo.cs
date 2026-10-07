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

    /// <summary>Played when a person climbs in. Same two sounds vanilla's transporters use.</summary>
    [UsedImplicitly]
    public SoundDef? pawnLoadedSound;

    /// <summary>Played when a person gets out.</summary>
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

            // Each bay is the slice of the hold its kind accepts, so two bays of one kind would both
            // claim the same things.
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
/// Owns a vehicle's hold, with one <see cref="CargoBay"/> per bay the def declares to describe it. Being
/// the holder itself is deliberate: it makes everything inside report a ThingComp as its parent holder,
/// which is what vanilla's "select the container" gizmo keys off, so a rider can point back at its
/// vehicle. Data only - who may climb in is CompVehicleBoarding, and the contents are drawn by
/// ITab_VehicleCargo.
/// </summary>
[UsedImplicitly]
public class CompVehicleCargo : ThingComp, IThingHolder, IThingHolderEvents<Thing> {
    public VehicleHold hold;

    public List<CargoBay> bays = [];

    /// <summary>
    /// What the player asked for but that is not aboard yet, in vanilla's transferable form. It is the
    /// contents tab's "to load" column, the Load dialog's starting counts, and what the hauling work giver
    /// reads to know what to send pawns after.
    /// </summary>
    public List<TransferableOneWay> toLoad = [];

    /// <summary>Whether the player has already been told this order cannot progress, so they are told once.</summary>
    private bool notifiedCantLoadMore;

    public CompVehicleCargo() {
        hold = new VehicleHold(this);
    }

    private CompProperties_VehicleCargo Props => (CompProperties_VehicleCargo)props;

    /// <summary>
    /// What the order still needs fetched, in plan order.
    /// </summary>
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
    /// Whether this belongs in a load order's candidate list: an item a bay would take. Forbidden items
    /// count, because the player should be able to see what is lying there and understand why it cannot be
    /// taken - the same way a transporter lists them.
    /// </summary>
    public bool AcceptsForLoad(Thing thing) {
        return thing is { Spawned: true, Destroyed: false } and not Pawn && Accepts(thing);
    }

    /// <summary>
    /// Whether a hauler may actually bring this: a candidate that is not forbidden to the player.
    /// </summary>
    /// <remarks>
    /// This is the load order's one admission rule, asked by all three parties that have to agree about what
    /// the order covers: the dialog that writes it, the question whether anything is left to do, and the
    /// work giver that fetches. They used to answer it separately, and the work giver - which did not check
    /// forbidden at all - would send haulers after a stack they must not touch while the other two treated
    /// the order as empty, which is how a job came to be handed out that could only fail.
    /// </remarks>
    public bool CanLoad(Thing thing) => AcceptsForLoad(thing) && !thing.IsForbidden(Faction.OfPlayer);

    /// <summary>
    /// Whether a load order is outstanding. Distinct from <see cref="AnythingLeftToLoad"/>: a plan can still
    /// be outstanding when nothing in it is currently fetchable, and the player must be able to cancel that
    /// too.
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

    /// <summary>
    /// Stops the load: forgets what is still wanted, and stands down anyone already sent for it. Whatever is
    /// already aboard stays aboard - this cancels fetching, it does not unload.
    /// </summary>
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

    /// <summary>How many more of this the accepting bay's capacity allows. Zero when no bay takes it.</summary>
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

    /// <summary>Records that <paramref name="count"/> of a wanted thing arrived.</summary>
    private void SubtractFromToLoadList(Thing thing, int count) {
        var existing = TransferableUtility.TransferableMatching(thing, toLoad, TransferAsOneMode.PodsOrCaravanPacking);
        if (existing is not { CountToTransfer: > 0 }) {
            return;
        }

        existing.AdjustBy(-Mathf.Min(existing.CountToTransfer, count));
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
        hold.TryDrop(thing, parent.Position, parent.Map, ThingPlaceMode.Near, count, out _, null,
            cell => !hull.Contains(cell));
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
        // Deep load replaces the instance, which is why the bays read it through this comp every time
        // instead of holding on to it.
        Scribe_Deep.Look(ref hold, "hold", this);
        Scribe_Collections.Look(ref toLoad, "toLoad", LookMode.Deep);
        Scribe_Values.Look(ref notifiedCantLoadMore, "notifiedCantLoadMore", defaultValue: false);

        if (Scribe.mode != LoadSaveMode.PostLoadInit) {
            return;
        }

        // Scribing a collection hands back no list at all when there was nothing in it. Same idiom as
        // Vehicle.ExposeData uses for parkedBlockers.
        toLoad ??= [];
    }

    /// <summary>
    /// Gives every pawn in the hold the job that says it is riding.
    /// </summary>
    /// <remarks>
    /// A pawn held in a spawned container is still ticked - ThingOwner.DoTick ticks the contents, which is
    /// what this comp calls - and a ticked pawn with no job of its own runs its think tree, where
    /// JobGiver_IdleWhileDespawned hands it IdleWhileDespawned. Its report string is an error aimed exactly at
    /// this case, because a rider stays on the colonist bar and so is asked what it is doing. Running after
    /// hold.DoTick means that fallback never survives the tick that produced it, and this comp runs before
    /// CompVehicleWorldTravel, so a rider always has the job before the vehicle can leave the map. A pawn in a
    /// mental state is left alone: the mental state owns its job.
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

        // Riding is a property of being in the hold, so it is maintained here rather than by every place a
        // pawn can end up in one - which also keeps the boarding job from having to interrupt and replace
        // itself from inside its own toil.
        EnsureRidersAreRiding();

        // Same cadence and shape as vanilla's transporter: every 60 ticks, when an order is outstanding but
        // nothing in it can be fetched, say so once. This is the case where a player would otherwise just
        // wonder why the count never reaches what they asked for.
        if (!parent.IsHashIntervalTick(60) || !parent.Spawned || notifiedCantLoadMore || !HasLoadOrder ||
            AnythingLeftToLoad) {
            return;
        }

        notifiedCantLoadMore = true;
        Messages.Message("Axle_CannotFinishLoading".Translate(parent.LabelShort, CannotLoadReason()), parent,
            MessageTypeDefOf.CautionInput);
    }

    /// <summary>Why the outstanding order cannot progress, in the words the player needs.</summary>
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

        // A vehicle that is replaced (held as a minified item, say) keeps its contents; anything else is
        // gone, and riding pawns must not go with it.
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