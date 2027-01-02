using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace TrksCompanions;

/// <summary>
/// Lets the owner ride a large companion that wears our saddle. The game does the riding itself, as with its horses. This only says who
/// may sit on it, where the seat is and how the animal moves. Horses, camels, elks and moose have their own saddles in the game and do
/// not need it. Which animals have it stands in assets/trkscompanions/patches/companions.json.
/// </summary>
public class CompanionMount(Entity entity) : EntityBehaviorRideable(entity)
{
    public const string Code = "trkscompanionmount";

    /// <summary>The place for the rider. The models of these animals have none, so it is added when somebody sits down.</summary>
    private const string SeatPoint = "TrksRider";

    /// <summary>Below this share of its energy or health it carries nobody.</summary>
    private const float TooTired = 5, TooHurt = 0.25f;

    private CompanionBehavior? companion;

    /// <summary>Other mods and our hunters know an animal that somebody rides by the name "rideable". A wild bear is none of them.</summary>
    public override string PropertyName() => Code;

    public override void Initialize(EntityProperties properties, JsonObject attributes)
    {
        Seats ??= [];
        string[] land = attributes["land"].AsArray<string>([])!, sea = attributes["sea"].AsArray<string>([])!;
        base.Initialize(properties, JsonObject.FromJson($$"""
            {
                seats: [{ apName: "{{SeatPoint}}", bodyYawLimit: 0, controllable: true, riderOffset: { x: 0, y: -0.55, z: 0 }, eyeOffsetX: -0.4 }],
                rideableGaitOrder: { Land: [{{Quoted(land)}}], Sea: [{{Quoted(sea)}}] },
                controls: { {{string.Join(", ", land.Concat(sea).Append("jump").Distinct().Select(gait => gait + ": " + RiderPose(gait, land)))}} }
            }
            """));
        CanSit += MaySit;
        CanRide += MayRide;
    }

    private static string Quoted(IEnumerable<string> words) => string.Join(", ", words.Select(word => $"\"{word}\""));

    // ---- How the rider sits ----

    /// <summary>The game has movements for riders of an elk. They fit for every animal of about that size.</summary>
    private static string RiderPose(string gait, string[] land)
    {
        bool isFastest = gait == land.LastOrDefault();
        var (pose, speed, isTurning) = gait switch
        {
            "idle" => ("idle", 1, true),
            "walkback" => ("walkback", 2.5, false),
            "jump" => ("jump", 1, false),
            "swimidle" or "swimforth" => ("walk", 1, false),
            _ when isFastest => ("run", 1.2, false),
            _ => ("trot", 1.5, true)
        };
        string animation = Animation("rideelk-" + pose, speed, gait == "jump" ? 10 : 1, 80 * (gait == "jump" ? 2 : 1));
        string turns = isTurning ? $", riderTurnLeftAnim: {Turn("left")}, riderTurnRightAnim: {Turn("right")}" : "";
        return $"{{ riderAnim: {animation}, passengerAnim: null{turns} }}";
    }

    private static string Turn(string side) => $"{{ animation: \"rideelk-turn-{side}\", animationSpeed: 1, weight: 0, easeInSpeed: 5, easeOutSpeed: 10, withFpVariant: true, blendMode: \"Average\" }}";

    private static string Animation(string name, double speed, int weight, int limbs)
    {
        string[] parts = ["LowerTorso", "UpperTorso", "UpperFootR", "UpperFootL", "LowerFootR", "LowerFootL"];
        return $"{{ animation: \"{name}\", animationSpeed: {speed.ToString(CultureInfo.InvariantCulture)}, weight: {weight}, withFpVariant: true, blendMode: \"Average\", "
            + $"elementWeight: {{ {string.Join(", ", parts.Select(part => $"{part}: {limbs}"))} }}, elementBlendMode: {{ {string.Join(", ", parts.Select(part => $"{part}: \"Average\""))} }} }}";
    }

    protected override IMountableSeat CreateSeat(string seatId, SeatConfig config) => new CompanionSeat(this, seatId, config);

    /// <summary>Adds the place for the rider to the model, in the middle of the saddle.</summary>
    private void FindSeat()
    {
        if (entity.AnimManager?.Animator is not AnimatorBase animator || animator.AttachmentPointByCode.ContainsKey(SeatPoint)) return;
        if (GearShapes.ModelOf(entity.Api, entity) is not { } model || GearShapes.SeatOf(model) is not { } seat || animator.GetPosebyName(seat.Element) is not { } pose) return;
        animator.AttachmentPointByCode[SeatPoint] = new AttachmentPointAndPose
        {
            AttachPoint = new AttachmentPoint { Code = SeatPoint, PosX = seat.Place.X, PosY = seat.Place.Y, PosZ = seat.Place.Z, ParentElement = pose.ForElement },
            CachedPose = pose
        };
    }

    /// <summary>A seat that finds its place on any animal.</summary>
    private sealed class CompanionSeat(CompanionMount mount, string seatId, SeatConfig config) : EntityRideableSeat(mount, seatId, config)
    {
        public override EntityPos SeatPosition
        {
            get
            {
                mount.FindSeat();
                return base.SeatPosition;
            }
        }

        public override Vec3f LocalEyePos
        {
            get
            {
                mount.FindSeat();
                return base.LocalEyePos;
            }
        }
    }

    public static bool IsRidden(Entity animal) => animal.GetBehavior<EntityBehaviorRideable>()?.AnyMounted() == true;

    // ---- Who may ride it ----

    /// <summary>A click with an empty hand on an animal with a saddle. With shift its window opens, with ctrl the player pets it.</summary>
    public static bool IsForRiding(CompanionBehavior companion, EntityPlayer person, ItemSlot hand)
        => companion.Species is { Mount: MountKind.Own, IsYoung: false } && companion.Gear.Saddle != null && hand.Empty && !person.Controls.ShiftKey && !person.Controls.CtrlKey
            && companion.Data is { IsTame: true, IsBadlyHurt: false, Carried: null } data && data.OwnerUid == person.PlayerUID && !CompanionLeash.IsOn(companion.entity);

    public override void OnInteract(EntityAgent byEntity, ItemSlot itemslot, Vec3d hitPosition, EnumInteractMode mode, ref EnumHandling handled)
    {
        if (mode == EnumInteractMode.Interact && byEntity is EntityPlayer person && Companion is { } companion && IsForRiding(companion, person, itemslot)) base.OnInteract(byEntity, itemslot, hitPosition, mode, ref handled);
    }

    private CompanionBehavior? Companion => companion ??= entity.GetBehavior<CompanionBehavior>();

    /// <summary>The server asks this again, no matter what the program of a player says.</summary>
    private bool MaySit(EntityAgent byEntity, out string? errorMessage)
    {
        errorMessage = null;
        return byEntity is EntityPlayer person && Companion is { } companion && companion.Data.IsTame && companion.Data.OwnerUid == person.PlayerUID && companion.Gear.Saddle != null;
    }

    private bool MayRide(IMountableSeat seat, out string? errorMessage)
    {
        errorMessage = Companion is not { } companion ? null : companion.Data[Trait.Energy] < TooTired ? "trkscompanions-tired" : companion.HealthShare < TooHurt ? "trkscompanions-hurt" : null;
        return errorMessage == null;
    }

    public override void DidMount(EntityAgent entityAgent)
    {
        base.DidMount(entityAgent);
        if (entity.GetBehavior<EntityBehaviorGait>() is { } gait) gait.MoveSpeedModifier = 1; // It may have been slowing down when the rider got on.
        Companion?.OnMounted();
    }

    public override void DidUnmount(EntityAgent entityAgent)
    {
        base.DidUnmount(entityAgent);
        Companion?.OnUnmounted();
    }

    public override WorldInteraction[] GetInteractionHelp(IClientWorldAccessor world, EntitySelection es, IClientPlayer player, ref EnumHandling handled) => [];
}
