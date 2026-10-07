using UnityEngine;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace Axle.World;

/// <remarks>
/// Not Caravan_PathFollower: it holds a private Caravan, so it cannot drive a non-caravan world object.
/// Unlike vanilla, which teleports a stuck caravan to the nearest walkable tile and destroys it, a vehicle
/// simply refuses to set off - losing a loaded vehicle to a stray terrain change is not acceptable.
/// </remarks>
public class VehicleWorldPathFollower(VehicleWorldObject owner) : IExposable {
    /// <summary>How far ahead vanilla looks for a newly impassable tile.</summary>
    private const int NodeLookahead = 20;

    private bool moving;

    /// <summary>
    /// Holding position, not stopping: the leg being crossed and the cost paid on it are left alone, so the
    /// vehicle keeps being drawn where it is.
    /// </summary>
    public bool paused;

    private PlanetTile destTile;

    private VehicleArrivalAction? arrivalAction;

    private WorldPath? curPath;

    private PlanetTile nextTile = PlanetTile.Invalid;
    private PlanetTile previousTileForDrawingIfInDoubt = PlanetTile.Invalid;
    private float nextTileCostLeft;
    private float nextTileCostTotal = 1f;

    public bool Moving => moving;

    public int TilesToGo => curPath is { Found: true } ? curPath.NodesLeftCount : 0;

    public string? ArrivalReport => arrivalAction?.ReportString;

    /// <summary>
    /// Where the vehicle is drawn part way through a leg: vanilla's caravan formula, interpolating by the
    /// fraction of the leg's cost already paid.
    /// </summary>
    public Vector3 TweenedPos {
        get {
            var worldGrid = Find.WorldGrid;
            if (!owner.Spawned || !moving) {
                return worldGrid.GetTileCenter(owner.Tile);
            }

            var paid = IsNextTilePassable() ? 1f - nextTileCostLeft / nextTileCostTotal : 0f;
            var from = nextTile != owner.Tile || !previousTileForDrawingIfInDoubt.Valid
                ? owner.Tile
                : previousTileForDrawingIfInDoubt;
            return worldGrid.GetTileCenter(nextTile) * paid + worldGrid.GetTileCenter(from) * (1f - paid);
        }
    }

    public void DrawPath() {
        if (curPath is not { Found: true } || curPath.NodesLeftCount <= 0) return;

        // Vanilla's chain drawing uses the caravan only for its live position; null is fine here, because the
        // one segment that does depend on that position is added below.
        curPath.DrawPath(null);

        const float offsetFromSurface = 0.08f;
        var from = owner.DrawPos;
        from += from.normalized * offsetFromSurface;
        var to = Find.WorldGrid.GetTileCenter(curPath.Peek(0));
        to += to.normalized * offsetFromSurface;

        if ((from - to).sqrMagnitude > 0.005f) {
            GenDraw.DrawWorldLineBetween(from, to);
        }
    }

    /// <summary>Ticks to cross one tile: vanilla's caravan unit.</summary>
    private int TicksPerTile => owner.Vehicle.props.worldTicksPerTile;

    public void ExposeData() {
        Scribe_Values.Look(ref moving, "moving", defaultValue: true);
        Scribe_Values.Look(ref paused, "paused", defaultValue: false);
        Scribe_Values.Look(ref destTile, "destTile");
        Scribe_Deep.Look(ref arrivalAction, "arrivalAction");
        Scribe_Values.Look(ref nextTile, "nextTile");
        Scribe_Values.Look(ref previousTileForDrawingIfInDoubt, "previousTileForDrawingIfInDoubt");
        Scribe_Values.Look(ref nextTileCostLeft, "nextTileCostLeft");
        Scribe_Values.Look(ref nextTileCostTotal, "nextTileCostTotal");

        // The path itself is deliberately not saved: nextTile and the cost left on it fully describe the leg,
        // so a load resumes mid-leg and only regenerates a path when the leg runs out.
        if (Scribe.mode == LoadSaveMode.PostLoadInit) {
            curPath = null;
        }
    }

    public bool StartPath(PlanetTile dest, VehicleArrivalAction? action = null) {
        paused = false;

        if (!IsPassable(owner.Tile)) {
            Log.Warning("Axle: " + owner + " cannot set off from impassable tile " + owner.Tile + ".");
            return false;
        }

        if (moving && curPath != null && destTile == dest) {
            arrivalAction = action;
            return true;
        }

        if (!Find.WorldReachability.CanReach(owner.Tile, dest)) {
            PatherFailed();
            return false;
        }

        destTile = dest;
        arrivalAction = action;
        if (!nextTile.Valid || !IsNextTilePassable()) {
            nextTile = owner.Tile;
            nextTileCostLeft = 0f;
        }

        if (owner.Tile == dest) {
            PatherArrived();
            return true;
        }

        curPath?.ReleaseToPool();
        curPath = null;
        moving = true;

        if (TrySetNewPath() && nextTileCostLeft <= 0f && moving) {
            TryEnterNextPathTile();
        }

        return true;
    }

    private void StopDead() {
        arrivalAction = null;
        curPath?.ReleaseToPool();
        curPath = null;
        moving = false;
        paused = false;
        nextTile = owner.Tile;
        nextTileCostLeft = 0f;
    }

    /// <summary>
    /// Vanilla's tick shape: pay down the current leg or advance a tile, never both in one tick. The world
    /// ticker passes delta 15 while the world view is not selected, so it has to be multiplied in.
    /// </summary>
    public void PatherTickInterval(int delta) {
        if (paused) {
            return;
        }

        // Vanilla's guard: an arrival action that stops being possible ends the journey with a word to the
        // player, rather than being quietly dropped on arrival.
        if (moving && arrivalAction != null && !arrivalAction.StillValid(owner.Vehicle, destTile).Accepted) {
            Messages.Message("Axle_ActionNoLongerValid".Translate(owner.Label), owner,
                MessageTypeDefOf.NegativeEvent, historical: false);
            StopDead();
            return;
        }

        if (nextTileCostLeft > 0f) {
            nextTileCostLeft -= CostToPayThisTick() * delta;
        } else if (moving) {
            TryEnterNextPathTile();
        }
    }

    private bool IsPassable(PlanetTile tile) => !Find.World.Impassable(tile);

    private bool IsNextTilePassable() => IsPassable(nextTile);

    private bool NeedNewPath() {
        if (!moving) {
            return false;
        }

        if (curPath == null || !curPath.Found || curPath.NodesLeftCount == 0) {
            return true;
        }

        for (var i = 0; i < NodeLookahead && i < curPath.NodesLeftCount; i++) {
            if (Find.World.Impassable(curPath.Peek(i))) {
                return true;
            }
        }

        return false;
    }

    private bool TrySetNewPath() {
        var path = GenerateNewPath();
        if (!path.Found) {
            PatherFailed();
            return false;
        }

        curPath?.ReleaseToPool();
        curPath = path;
        return true;
    }

    private WorldPath GenerateNewPath() {
        // Path from the tile being entered, not the one being stood on, so a replan mid-leg does not send the
        // vehicle back a tile first. A null caravan only changes the cost scale, not the route.
        var from = moving && nextTile.Valid && IsNextTilePassable() ? nextTile : owner.Tile;
        var path = from.Layer.Pather.FindPath(from, destTile, null);

        if (path.Found && from != owner.Tile) {
            if (path.NodesLeftCount >= 2 && path.Peek(1) == owner.Tile) {
                // The new route goes back the way we came: mirror the progress already made on this leg.
                path.ConsumeNextNode();
                if (moving) {
                    previousTileForDrawingIfInDoubt = nextTile;
                    nextTile = owner.Tile;
                    nextTileCostLeft = nextTileCostTotal - nextTileCostLeft;
                }
            } else {
                path.AddNodeAtStart(owner.Tile);
            }
        }

        return path;
    }

    private void TryEnterNextPathTile() {
        if (!IsNextTilePassable()) {
            PatherFailed();
            return;
        }

        owner.Tile = nextTile;

        if (!NeedNewPath() || TrySetNewPath()) {
            if (owner.Tile == destTile) {
                PatherArrived();
            } else if (curPath!.NodesLeftCount == 0) {
                Log.Error("Axle: " + owner + " ran out of path nodes; treating it as arrived.");
                PatherArrived();
            } else {
                SetupMoveIntoNextTile();
            }
        }
    }

    private void SetupMoveIntoNextTile() {
        if (curPath!.NodesLeftCount < 2) {
            Log.Error("Axle: " + owner + " ran out of path nodes while driving to " + destTile + ".");
            PatherFailed();
            return;
        }

        nextTile = curPath.ConsumeNextNode();
        previousTileForDrawingIfInDoubt = PlanetTile.Invalid;
        if (Find.World.Impassable(nextTile)) {
            Log.Error("Axle: " + owner + " is entering impassable tile " + nextTile + ".");
        }

        nextTileCostTotal = nextTileCostLeft = CostToMove(owner.Tile, nextTile);
    }

    /// <summary>Vanilla's terrain, road and season arithmetic, which needs no caravan.</summary>
    private int CostToMove(PlanetTile start, PlanetTile end) =>
        Caravan_PathFollower.CostToMove(TicksPerTile, start, end);

    /// <summary>One cost unit per tick, but never less than a 1/30000th slice of the leg (vanilla's cap).</summary>
    private float CostToPayThisTick() {
        var pay = 1f;
        if (DebugSettings.fastCaravans) {
            pay = 100f;
        }

        var minimum = nextTileCostTotal / Caravan_PathFollower.MaxMoveTicks;
        return pay < minimum ? minimum : pay;
    }

    /// <summary>Vanilla's shape: take the action aside before stopping, then run it if it is still valid at
    /// the tile actually reached.</summary>
    private void PatherArrived() {
        var action = arrivalAction;
        StopDead();

        if (action != null) {
            if (action.StillValid(owner.Vehicle, owner.Tile).Accepted) {
                action.Arrived(owner);
                return;
            }

            Messages.Message("Axle_ArrivedActionFailed".Translate(owner.Label), owner,
                MessageTypeDefOf.NegativeEvent, historical: false);
            return;
        }

        Messages.Message("Axle_Arrived".Translate(owner.Label), owner,
            MessageTypeDefOf.TaskCompletion);
    }

    private void PatherFailed() => StopDead();
}