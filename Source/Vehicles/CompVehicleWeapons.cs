using JetBrains.Annotations;
using UnityEngine;
using RimWorld;
using Verse;
using Verse.AI;

namespace Axle.Vehicles;

/// <summary>
/// The vehicle's armament, as turrets and the weapons coaxially mounted on them.
/// </summary>
[UsedImplicitly]
public class CompVehicleWeapons : ThingComp {
    /// <summary>Vanilla's interval between target scans.</summary>
    private const int TargetScanInterval = 15;

    private List<TurretStation> turrets = [];

    private CompProperties_VehicleWeapons Props => (CompProperties_VehicleWeapons)props;

    private int VerbCount => parent.GetComp<CompEquippable>()?.AllVerbs.Count ?? 0;

    public override void PostSpawnSetup(bool respawningAfterLoad) {
        base.PostSpawnSetup(respawningAfterLoad);

        if (turrets.Count != Props.turrets.Count) {
            turrets = [];
            foreach (var turret in Props.turrets) {
                turrets.Add(new TurretStation(turret));
            }
        } else {
            for (var i = 0; i < turrets.Count; i++) {
                turrets[i].props = Props.turrets[i];
            }
        }

        foreach (var turret in turrets) {
            turret.Bind(this);
        }
    }

    public override void CompTick() {
        if (!parent.Spawned || VerbCount == 0) {
            return;
        }

        foreach (var turret in turrets) {
            turret.Tick();
        }
    }

    public override void PostExposeData() {
        base.PostExposeData();
        Scribe_Collections.Look(ref turrets, "turrets", LookMode.Deep);
    }

    /// <summary>
    /// Draws every turret at its own mount, turned by its own aim. The mount offset is applied in the body's frame
    /// - where the hull it is bolted to is - while the sprite faces the turret's own aim.
    /// </summary>
    public void DrawTurrets(Vector3 drawLoc, float heading, Rot4 rot) {
        foreach (var turret in turrets) {
            var material = VehicleWeaponMaterials.For(turret.props.texPath);
            if (material == null) {
                continue;
            }

            var size = turret.props.drawSize;
            var matrix = Matrix4x4.TRS(turret.Position(drawLoc, heading, rot),
                Quaternion.Euler(0f, turret.aimAngle, 0f), new Vector3(size.x, 1f, size.y));
            Graphics.DrawMesh(MeshPool.plane10, matrix, material, 0);
        }
    }

    /// <summary>Vanilla's sight rule except the ray starts at the footprint cell nearest the target and skips the
    /// vehicle's own cells: a stopped vehicle is filled with invisible wall, so a ray cast from inside it would be
    /// blocked by itself. Past the footprint it is vanilla's rule exactly.</summary>
    private static bool HasLineOfSightTo(Thing thing, Vehicle vehicle) {
        var occupied = vehicle.OccupiedRect();
        var targetCells = thing.OccupiedRect();
        var start = occupied.ClosestCellTo(thing.Position);

        foreach (var cell in GenSight.PointsOnLineOfSight(start, thing.Position)) {
            // Its own cells do not have to be see-over-able: a wall is not something you look over, it is
            // something you look at, and vanilla's sight rule stops short of the target for the same reason.
            if (cell == start || occupied.Contains(cell) || targetCells.Contains(cell)) continue;

            if (!cell.CanBeSeenOverFast(vehicle.Map)) {
                return false;
            }
        }

        return true;
    }

    private static bool WantsToShoot(Thing thing, Vehicle vehicle) =>
        thing is not Pawn pawn ||
        ((pawn.Faction != Faction.OfPlayer || !pawn.IsPrisoner) && !GenAI.MachinesLike(vehicle.Faction, pawn));

    private static float BearingTo(LocalTargetInfo targ, Vehicle vehicle) =>
        (targ.Cell.ToVector3Shifted() - vehicle.DrawPos).AngleFlat();

    public override IEnumerable<Gizmo> CompGetGizmosExtra() {
        if (parent.Faction != Faction.OfPlayer) {
            yield break;
        }

        foreach (var turret in turrets) {
            foreach (var weapon in turret.Weapons) {
                if (weapon.Verb is null) continue;

                // One gizmo per weapon: its commands are nested as quarters of a single cell rather than
                // drawn as a separate button each.
                var commands = new Command_VehicleWeapon { station = weapon };

                commands.Add(new Command_Target {
                    defaultLabel = weapon.LabelCap,
                    defaultDesc = "CommandSetForceAttackTargetDesc".Translate(),
                    icon = ContentFinder<Texture2D>.Get("UI/Commands/Attack"),
                    hotKey = KeyBindingDefOf.Misc4,
                    targetingParams = new TargetingParameters {
                        canTargetPawns = true,
                        canTargetBuildings = true,
                        canTargetLocations = true,
                        canTargetSelf = false,
                        mapObjectTargetsMustBeAutoAttackable = false,
                    },
                    action = weapon.SetForcedTarget,
                });

                commands.Add(new Command_Toggle {
                    defaultLabel = "CommandHoldFire".Translate() + ": " + weapon.LabelCap,
                    defaultDesc = "CommandHoldFireDesc".Translate(),
                    icon = ContentFinder<Texture2D>.Get("UI/Commands/HoldFire"),
                    hotKey = KeyBindingDefOf.Misc6,
                    isActive = () => weapon.holdFire,
                    toggleAction = weapon.ToggleHoldFire,
                });

                if (weapon.ForcedTarget.IsValid) {
                    commands.Add(new Command_Action {
                        defaultLabel = "CommandStopForceAttack".Translate() + ": " + weapon.LabelCap,
                        defaultDesc = "CommandStopForceAttackDesc".Translate(),
                        icon = ContentFinder<Texture2D>.Get("UI/Commands/Halt"),
                        hotKey = KeyBindingDefOf.Misc5,
                        action = weapon.ClearForcedTarget,
                    });
                }

                yield return commands;
            }
        }
    }

    /// <summary>
    /// A weapon's commands, laid out in the four quarters of one ordinary-sized gizmo, in reading order. The
    /// quarters are drawn here because a command draws itself full-height and cannot fit in one, but clicks are
    /// handed to the command itself, so targeting and toggling stay vanilla's.
    /// </summary>
    // ReSharper disable once InconsistentNaming
    private static readonly Vector2[] Quarters = [new(0f, 0f), new(1f, 0f), new(0f, 1f), new(1f, 1f)];

    // ReSharper disable once InconsistentNaming
    private class Command_VehicleWeapon : Gizmo {
        public WeaponStation station = null!;

        private readonly List<Command> parts = [];

        public void Add(Command part) => parts.Add(part);

        public override float GetWidth(float maxWidth) => Height;

        public override GizmoResult GizmoOnGUI(Vector2 topLeft, float maxWidth, GizmoRenderParms parms) {
            const float quarter = Height / 2f;
            var cell = new Rect(topLeft.x, topLeft.y, Height, Height);

            Text.Font = GameFont.Tiny;

            // One vanilla command background for the whole gizmo, with the parts nested inside it.
            GUI.color = Color.white;
            GenUI.DrawTextureWithMaterial(cell, parts[0].BGTexture, null);

            for (var i = 0; i < parts.Count; i++) {
                var part = parts[i];
                var at = Quarters[i];
                var rect = new Rect(cell.x + at.x * quarter, cell.y + at.y * quarter, quarter, quarter);
                var icon = part.icon;
                if (icon == null) continue;

                if (Mouse.IsOver(rect)) {
                    Widgets.DrawLightHighlight(rect);
                }

                GUI.color = part is Command_Toggle { isActive: not null } toggle && toggle.isActive()
                    ? Color.green
                    : Color.white;
                Widgets.DrawTextureFitted(rect.ContractedBy(5f), icon, 1f);
                GUI.color = Color.white;

                if (Widgets.ButtonInvisible(rect)) {
                    part.ProcessInput(Event.current);
                }

                TooltipHandler.TipRegion(rect, part.defaultDesc);
            }

            var label = station.LabelCap;
            // ReSharper disable once InvertIf
            if (!label.NullOrEmpty()) {
                var labelHeight = Text.CalcHeight(label, cell.width + 0.1f);
                var labelRect = new Rect(cell.x, cell.yMax - labelHeight + 12f, cell.width, labelHeight);
                GUI.DrawTexture(labelRect, TexUI.GrayTextBG);
                Text.Anchor = TextAnchor.UpperCenter;
                Widgets.Label(labelRect, label);
                Text.Anchor = TextAnchor.UpperLeft;
            }

            return new GizmoResult(GizmoState.Clear);
        }
    }

    private Verb? VerbAt(int index) {
        var verbs = parent.GetComp<CompEquippable>()?.AllVerbs;
        return verbs != null && index >= 0 && index < verbs.Count ? verbs[index] : null;
    }

    [UsedImplicitly]
    public class TurretStation : IExposable {
        public VehicleTurretProps props = null!;

        public float aimAngle;

        public Vehicle vehicle = null!;

        public IReadOnlyList<WeaponStation> Weapons => weapons;
        private List<WeaponStation> weapons = [];

        public TurretStation() { }

        public TurretStation(VehicleTurretProps props) {
            this.props = props;
        }

        public void Bind(CompVehicleWeapons owner) {
            vehicle = (Vehicle)owner.parent;

            if (weapons.Count != props.weapons.Count) {
                weapons = [];
                foreach (var weapon in props.weapons) {
                    weapons.Add(new WeaponStation(weapon));
                }
            } else {
                for (var i = 0; i < weapons.Count; i++) {
                    weapons[i].props = props.weapons[i];
                }
            }

            foreach (var weapon in weapons) {
                weapon.Bind(this, owner.VerbAt(weapon.props.verbIndex));
            }
        }

        public void ExposeData() {
            Scribe_Values.Look(ref aimAngle, "aimAngle");
            Scribe_Collections.Look(ref weapons, "weapons", LookMode.Deep);
        }

        public Vector3 Position(Vector3 drawLoc, float heading, Rot4 rot) {
            var offset = rot.IsHorizontal ? props.mountOffsetHorizontal : props.mountOffsetVertical;
            var local = new Vector3(rot == Rot4.West ? -offset.x : offset.x, 0f, offset.y);
            var position = drawLoc + Quaternion.Euler(0f, heading, 0f) * local;
            position.y += 0.01f;
            return position;
        }

        public Vector3 MuzzleFrom(Vehicle vehicle, Vector2 muzzle) =>
            Position(vehicle.DrawPos, vehicle.follower.Heading, vehicle.Rotation)
            + Quaternion.Euler(0f, aimAngle, 0f) * new Vector3(muzzle.x, 0f, muzzle.y);

        public void Tick() {
            if (!vehicle.Spawned) {
                return;
            }

            // The turret does not search for itself. It aims at whatever the weapon it is built around - the one
            // written first, which for a tank is its main gun - is engaging, so the two can never disagree.
            var heading = vehicle.follower.Heading;
            var target = weapons.Count > 0 ? weapons[0].Target : LocalTargetInfo.Invalid;
            var wanted = target.IsValid ? BearingTo(target, vehicle) : heading;
            aimAngle = Mathf.MoveTowardsAngle(aimAngle, wanted, props.turnSpeed / GenTicks.TicksPerRealSecond);

            foreach (var weapon in weapons) {
                weapon.Tick(vehicle);
            }
        }
    }

    [UsedImplicitly]
    public class WeaponStation : IExposable, IAttackTargetSearcher {
        /// <summary>How close the turret has to be to the target when the weapon declares no arc, in degrees.</summary>
        private const float OnTarget = 4f;

        public VehicleWeaponProps props = null!;

        public bool holdFire;

        /// <summary>What this weapon is engaging, and so what the turret carrying it aims at.</summary>
        public LocalTargetInfo Target => forcedTarget.IsValid ? forcedTarget : target;

        public LocalTargetInfo ForcedTarget => forcedTarget;

        public Verb? Verb { get; private set; }

        /// <summary>The weapon's name, from the verb it fires, so every command can say which weapon it is for.</summary>
        public string LabelCap => Verb?.verbProps.label.NullOrEmpty() == false
            ? Verb.verbProps.label.CapitalizeFirst()
            : "";

        private TurretStation turret = null!;
        private LocalTargetInfo target = LocalTargetInfo.Invalid;
        private LocalTargetInfo forcedTarget = LocalTargetInfo.Invalid;
        private int burstCooldownTicksLeft;
        private int burstWarmupTicksLeft;
        private int muzzleIndex;

        public WeaponStation() { }

        public WeaponStation(VehicleWeaponProps props) {
            this.props = props;
        }

        Thing IAttackTargetSearcher.Thing => turret.vehicle;

        Verb IAttackTargetSearcher.CurrentEffectiveVerb => Verb!;

        public LocalTargetInfo LastAttackedTarget { get; private set; } = LocalTargetInfo.Invalid;

        public int LastAttackTargetTick { get; private set; }

        public void Bind(TurretStation turret, Verb? verb) {
            this.turret = turret;
            Verb = verb;

            if (verb is Verb_VehicleWeapon weaponVerb) {
                weaponVerb.station = this;
            }

            if (verb != null) {
                verb.caster = turret.vehicle;
                verb.castCompleteCallback = BurstComplete;
            }
        }

        public void ExposeData() {
            Scribe_Values.Look(ref holdFire, "holdFire");
            Scribe_TargetInfo.Look(ref forcedTarget, "forcedTarget");
            Scribe_Values.Look(ref burstCooldownTicksLeft, "burstCooldownTicksLeft");
            Scribe_Values.Look(ref burstWarmupTicksLeft, "burstWarmupTicksLeft");
            Scribe_Values.Look(ref muzzleIndex, "muzzleIndex");
            Scribe_TargetInfo.Look(ref target, "target");
        }

        public void SetForcedTarget(LocalTargetInfo targ) {
            if (!targ.IsValid) {
                ClearForcedTarget();
                return;
            }

            var vehicle = turret.vehicle;
            if (targ.Cell.DistanceTo(vehicle.Position) < Verb!.verbProps.EffectiveMinRange(targ, vehicle)) {
                Messages.Message("MessageTargetBelowMinimumRange".Translate(), vehicle,
                    MessageTypeDefOf.RejectInput, historical: false);
                return;
            }

            if (targ.Cell.DistanceTo(vehicle.Position) > Verb.EffectiveRange) {
                Messages.Message("MessageTargetBeyondMaximumRange".Translate(), vehicle,
                    MessageTypeDefOf.RejectInput, historical: false);
                return;
            }

            if (targ.Thing is { } thing && !HasLineOfSightTo(thing, vehicle)) {
                Messages.Message("CannotFire".Translate(), vehicle, MessageTypeDefOf.RejectInput,
                    historical: false);
                return;
            }

            forcedTarget = targ;
            (Verb as Verb_VehicleWeapon)?.CancelBurst();
            if (burstWarmupTicksLeft <= 0) {
                burstWarmupTicksLeft = 1;
            }
        }

        public void ClearForcedTarget() {
            forcedTarget = LocalTargetInfo.Invalid;
            (Verb as Verb_VehicleWeapon)?.CancelBurst();
        }

        public void ToggleHoldFire() {
            holdFire = !holdFire;
            if (holdFire) {
                ClearForcedTarget();
            }
        }

        public void Tick(Vehicle vehicle) {
            if (Verb == null) return;

            if (forcedTarget.ThingDestroyed) {
                ClearForcedTarget();
            }

            if (burstCooldownTicksLeft > 0) {
                burstCooldownTicksLeft--;
            }

            if (Verb.state == VerbState.Bursting) return;

            if (!StillShootable(vehicle)) {
                target = LocalTargetInfo.Invalid;
            }

            // Looking for the next target is not held back by the cooldown: a weapon reloads while it keeps its
            // sights on what is coming, and gating the search too would leave it idle between kills.
            if (burstWarmupTicksLeft > 0) {
                burstWarmupTicksLeft--;
            } else if (!target.IsValid && vehicle.IsHashIntervalTick(TargetScanInterval)) {
                var found = AttackTargetFinder.BestShootTargetFromCurrentPosition(this,
                    TargetScanFlags.NeedThreat | TargetScanFlags.NeedAutoTargetable,
                    thing => WantsToShoot(thing, turret.vehicle)
                             && HasLineOfSightTo(thing, turret.vehicle));
                target = found is Thing thing ? new LocalTargetInfo(thing) : LocalTargetInfo.Invalid;

                if (target.IsValid) {
                    burstWarmupTicksLeft = Mathf.Max(1, Verb.verbProps.warmupTime.SecondsToTicks());
                }
            }

            // The turret is the mount: nothing leaves until it lies inside this weapon's arc of where it points,
            // and - for a weapon with no arc of its own - until the turret is actually on the target.
            if (!holdFire && burstCooldownTicksLeft <= 0 && burstWarmupTicksLeft <= 0 && InArc()) {
                Fire(Target);
            }
        }

        /// <summary>
        /// Whether what this weapon is engaging is still worth engaging. A target is held until it is gone, out
        /// of reach or out of sight, rather than re-picked every search: the finder avoids whatever it last shot
        /// at, so searching again mid-target would swing between two enemies.
        /// </summary>
        private bool StillShootable(Vehicle vehicle) =>
            target is { IsValid: true, Thing: { Spawned: true } thing } &&
            WantsToShoot(thing, vehicle) &&
            HasLineOfSightTo(thing, vehicle) &&
            target.Cell.DistanceTo(vehicle.Position) <=
            Verb!.EffectiveRange;

        public Vector3 MuzzleFrom(Vehicle vehicle) {
            var muzzle = props.muzzleOffsets.Count == 0
                ? Vector2.zero
                : props.muzzleOffsets[muzzleIndex++ % props.muzzleOffsets.Count];
            return turret.MuzzleFrom(vehicle, muzzle);
        }

        /// <summary>
        /// Whether the target lies in this weapon's arc, counted from where the turret points. An arc of zero -
        /// the default - means the turret itself must be on the target, which is how a turret's main gun is aimed;
        /// a wider arc lets a coaxially mounted weapon engage whatever the turret is near.
        /// </summary>
        private bool InArc() {
            if (!Target.IsValid) {
                return false;
            }

            var min = props.arcMin;
            var max = props.arcMax;
            if (min == 0f && max == 0f) {
                min = -OnTarget;
                max = OnTarget;
            }

            var offset = Mathf.DeltaAngle(turret.aimAngle, BearingTo(Target, turret.vehicle));
            return offset >= min && offset <= max;
        }

        private void Fire(LocalTargetInfo targ) {
            if (!Verb!.TryStartCastOn(targ)) return;

            LastAttackedTarget = targ;
            LastAttackTargetTick = Find.TickManager.TicksGame;
        }

        private void BurstComplete() {
            burstCooldownTicksLeft = props.burstCooldown.SecondsToTicks();
        }
    }
}

[UsedImplicitly]
public class VehicleTurretProps {
    [UsedImplicitly]
    public string texPath = "";

    /// <summary>World size of the turret sprite, as its own canvas - not the body's, which may differ.</summary>
    [UsedImplicitly]
    public Vector2 drawSize = new(3f, 3f);

    /// <summary>
    /// Where the turret is bolted, in the body's own frame: x to its right, z towards its nose. Two of them
    /// because the north/south pair and the east/west one are mirrored images, so the south and west cases
    /// follow by flipping the sideways part.
    /// </summary>
    [UsedImplicitly]
    public Vector2 mountOffsetVertical = new(0f, -0.3f);

    [UsedImplicitly]
    public Vector2 mountOffsetHorizontal = new(-0.15f, -0.25f);

    /// <summary>Degrees per second.</summary>
    [UsedImplicitly]
    public float turnSpeed = 90f;

    [UsedImplicitly]
    public List<VehicleWeaponProps> weapons = [];
}

[UsedImplicitly]
public class VehicleWeaponProps {
    /// <summary>Which of the def's verbs this weapon fires, in declaration order.</summary>
    [UsedImplicitly]
    public int verbIndex;

    /// <summary>
    /// Where shots leave from, in the turret's own frame, one entry per barrel: a twin weapon alternates between
    /// them. Defined once because the turret's sprite is one image turned by its aim, not one per orientation.
    /// </summary>
    [UsedImplicitly]
    public List<Vector2> muzzleOffsets = [];

    /// <summary>
    /// The accuracy stat a vanilla turret carries. Negative leaves it to the vehicle's own; a vehicle without
    /// one shoots perfectly, so it is worth setting.
    /// </summary>
    [UsedImplicitly]
    public float accuracy = -1f;

    [UsedImplicitly]
    public float burstCooldown = 2f;

    /// <summary>
    /// The arc it may shoot in, in degrees either side of where the turret points. Left at zero, the weapon
    /// needs the turret itself to be on the target.
    /// </summary>
    [UsedImplicitly]
    public float arcMin;

    [UsedImplicitly]
    public float arcMax;
}

// ReSharper disable once InconsistentNaming
public class CompProperties_VehicleWeapons : CompProperties {
    [UsedImplicitly]
    public List<VehicleTurretProps> turrets = [];

    public CompProperties_VehicleWeapons() {
        compClass = typeof(CompVehicleWeapons);
    }
}