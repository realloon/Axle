using UnityEngine;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace Axle.World;

/// <summary>
/// Drives a vehicle from tile to tile on the world map.
/// </summary>
/// <remarks>
/// Vanilla's only world-scale mover is Caravan_PathFollower, and it holds a private Caravan, so it cannot be
/// reused by a world object that is not a caravan. This mirrors its essential loop - the same state, the
/// same cost arithmetic, the same twenty-node staleness check - and drops everything that exists only
/// because its owner has pawns: rest, mental breaks, immobilisation by mass, the night-rest final push and
/// arrival actions. Time is paid in the same units as a caravan's, so a vehicle's pace is comparable to one.
/// One deliberate divergence: where vanilla teleports its owner to the nearest walkable tile and destroys it
/// when there is none, a vehicle in that state simply refuses to set off, because losing a loaded vehicle to
/// a stray terrain change is not an acceptable failure.
/// </remarks>
public class VehicleWorldPathFollower(VehicleWorldObject owner) : IExposable {
    /// <summary>How far ahead vanilla looks for a tile that has become impassable.</summary>
    private const int NodeLookahead = 20;

    private bool moving;

    /// <summary>
    /// Holding position. Deliberately not the same as stopping: the leg being crossed and the cost paid on
    /// it stay exactly as they were, so a halted vehicle keeps being drawn where it is instead of snapping
    /// back to the tile it set off from.
    /// </summary>
    public bool paused;

    private PlanetTile destTile;

    /// <summary>What to do on arrival, if the order named something - vanilla keeps one of these too.</summary>
    private VehicleArrivalAction? arrivalAction;

    private WorldPath? curPath;

    private PlanetTile nextTile = PlanetTile.Invalid;
    private PlanetTile previousTileForDrawingIfInDoubt = PlanetTile.Invalid;
    private float nextTileCostLeft;
    private float nextTileCostTotal = 1f;

    public bool Moving => moving;

    /// <summary>Tiles still to be crossed on the current path, for the inspect string.</summary>
    public int TilesToGo => curPath is { Found: true } ? curPath.NodesLeftCount : 0;

    /// <summary>What the order will do on arrival, for the inspect string.</summary>
    public string? ArrivalReport => arrivalAction?.ReportString;

    /// <summary>
    /// Where the vehicle has to be drawn, part way through a leg. This is vanilla's own caravan formula:
    /// interpolate between the tile being left and the tile being entered by how much of the leg's cost has
    /// been paid. Without it the icon would jump a whole tile at a time, which reads as "not moving".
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

    /// <summary>
    /// Draws the planned route the way vanilla draws a caravan's: the nodes as a chain of lines, plus the
    /// leg from where the vehicle is drawn right now to the first node.
    /// </summary>
    public void DrawPath() {
        if (curPath is not { Found: true } || curPath.NodesLeftCount <= 0) return;

        // Vanilla's own line drawing needs nothing of the caravan it takes except its live position, so it
        // draws the chain for us; the one segment that does depend on that position is added below.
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

    /// <summary>Ticks to cross one tile, in vanilla's caravan unit: the vehicle's own number.</summary>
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

        // The path itself is deliberately not saved. The leg being crossed is fully described by nextTile
        // and the cost left on it, so a load resumes mid-leg and only regenerates a path when the leg runs
        // out - which is also why there is no repath-on-load hook like vanilla's.
        if (Scribe.mode == LoadSaveMode.PostLoadInit) {
            curPath = null;
        }
    }

    /// <summary>Sets off for a tile, replacing any journey already under way.</summary>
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
    /// Vanilla's tick shape: pay down the current leg, or advance a tile - never both in one tick. The
    /// world ticker calls this with a delta of 15 while the world view is not selected, so the delta has to
    /// be multiplied in or a journey runs fifteen times too slow.
    /// </summary>
    public void PatherTickInterval(int delta) {
        if (paused) {
            return;
        }

        // Vanilla's own guard: an arrival action that stops being possible on the way ends the journey with a
        // word to the player, rather than being quietly dropped when the vehicle gets there.
        if (moving && arrivalAction != null && !arrivalAction.StillValid(owner.Vehicle, destTile).Accepted) {
            Messages.Message("Axle: " + owner.Label + " can no longer do that at its destination.", owner,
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
        // Path from the tile being entered rather than the one being stood on, so a replan mid-leg does not
        // send the vehicle back a tile first. A null caravan is allowed: it only changes the cost scale the
        // pathfinder uses internally, and the tile sequence of the best route is the same either way.
        var from = moving && nextTile.Valid && IsNextTilePassable() ? nextTile : owner.Tile;
        var path = from.Layer.Pather.FindPath(from, destTile, null);

        if (path.Found && from != owner.Tile) {
            if (path.NodesLeftCount >= 2 && path.Peek(1) == owner.Tile) {
                // The new route goes back the way we came, so mirror the progress already made on this leg
                // instead of restarting it.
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

    /// <summary>The terrain, road and season arithmetic is vanilla's own, and needs no caravan to run.</summary>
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

    /// <summary>
    /// Vanilla's shape: take the action aside, stop, then run it if it is still worth doing at the tile
    /// actually reached. Otherwise the arrival is simply announced.
    /// </summary>
    private void PatherArrived() {
        var action = arrivalAction;
        StopDead();

        if (action != null) {
            if (action.StillValid(owner.Vehicle, owner.Tile).Accepted) {
                action.Arrived(owner);
                return;
            }

            Messages.Message("Axle: " + owner.Label + " has arrived, but cannot do that here after all.", owner,
                MessageTypeDefOf.NegativeEvent, historical: false);
            return;
        }

        Messages.Message("Axle: " + owner.Label + " has arrived at its destination.", owner,
            MessageTypeDefOf.TaskCompletion);
    }

    private void PatherFailed() => StopDead();
}