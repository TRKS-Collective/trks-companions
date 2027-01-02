using System;
using System.Collections.Generic;
using System.Linq;
using TrksCore.Api;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;
using Vintagestory.API.Util;
using Answer = (bool Success, string Text);

namespace TrksCompanions;

/// <summary>
/// The server side of companions: who owns which animal, taming, orders and notices. What a single animal does all day is in
/// CompanionBehavior (its condition) and CompanionMind (its decisions).
/// </summary>
public sealed class CompanionModule : IDisposable
{
    /// <summary>From this trust on it also listens to people its owner chose.</summary>
    public const int TrustToShare = 85;

    private const int RefreshMs = 1000, MaxNameLength = 24;
    public const double HearingDistance = 60;

    /// <summary>So nobody keeps clicking.</summary>
    public const int PetEveryMs = 1500;

    private const double SharedDistance = 30, LostDistance = 100, PetDistance = 5, HoursBetweenPettings = 1, HoursBetweenGames = 0.5;
    private const double DaysUntilHoney = 7;
    private const int MapStep = 4, TrailsMs = 2000, DungMs = 30000;
    private const int FightMs = 10000, WarnAgainMs = 90000;

    private readonly ICoreServerAPI api;
    private readonly CompanionStore store;

    // The animals the game has in memory at the moment, by id.
    private readonly Dictionary<string, CompanionBehavior> loaded = new();

    // What each player got last, so only changes are sent.
    private readonly Dictionary<string, byte[]> lastSent = new();

    // What owners are fighting against, so followers help.
    private readonly Dictionary<string, (long EntityId, long UntilMs)> fights = new();
    private readonly Dictionary<string, long> nextWarningMs = new();

    /// <summary>Where animals dug, and until when there is nothing to find again.</summary>
    public Dictionary<BlockPos, double> DugAt { get; } = new();

    public bool HasHoney(BlockPos hive) => store.HasHoney(hive, Now);

    public void TakeHoney(BlockPos hive) => store.TakeHoney(hive, Now + DaysUntilHoney * api.World.Calendar.HoursPerDay);

    private IServerNetworkChannel? channel;
    private readonly List<long> listeners = new();

    public CompanionModule(ICoreServerAPI api, CompanionsConfig config)
    {
        this.api = api;
        Config = config;
        store = new CompanionStore(api);
        Dung = new AnimalDung(api, config);
        Trails = new Trails(api);
        Strays = new Strays(api, this);
        Packs = new Packs(api, this);
    }

    public CompanionsConfig Config { get; }

    public AnimalDung Dung { get; }

    public Trails Trails { get; }

    public Strays Strays { get; }

    public Packs Packs { get; }

    private readonly PingOrders pings = new();

    public bool IsOn => Config.Enabled;

    private double Now => api.World.Calendar.TotalHours;

    public void Start()
    {
        channel = api.Network.RegisterChannel(CompanionNetwork.ChannelName);
        foreach (var type in CompanionNetwork.MessageTypes) channel.RegisterMessageType(type);
        channel.SetMessageHandler<CompanionRequest>(OnRequest);

        DebugCommand.Add(api, PlayerText.Texts, "companion-notices", "debug-companion-notices", ShowSampleNotices);
        DebugCommand.Add(api, PlayerText.Texts, "companion-trails", "debug-companion-trails", ShowTrails);
        DebugCommand.Add(api, PlayerText.Texts, "companion-effects", "debug-companion-effects", ShowSampleEffects);
        DebugCommand.Add(api, PlayerText.Texts, "companion-pen", "debug-companion-pen", ShowPen);
        api.Event.OnPlayerInteractEntity += OnPlayerHits;
        api.Event.BreakBlock += OnBreakBlock;
        api.Event.PlayerNowPlaying += TellMissed;
        api.Event.PlayerDisconnect += Forget;
        api.Event.RegisterEventBusListener(OnTeleport, filterByEventName: SafeTeleport.TeleportingEvent);
        api.Event.RegisterEventBusListener(OnPing, filterByEventName: PingOrders.EventName);
        api.Event.OnPlayerInteractEntity += OnPlayerLifts;
        listeners.Add(api.Event.RegisterGameTickListener(_ => Refresh(), RefreshMs));
        listeners.Add(api.Event.RegisterGameTickListener(_ => { if (IsOn && Config.Work) Trails.Update(); }, TrailsMs));
        listeners.Add(api.Event.RegisterGameTickListener(_ => Dung.Update(), DungMs));
        listeners.Add(api.Event.RegisterGameTickListener(_ => Strays.Update(), Strays.EveryMs));
    }

    public void Dispose()
    {
        api.Event.OnPlayerInteractEntity -= OnPlayerHits;
        api.Event.BreakBlock -= OnBreakBlock;
        api.Event.PlayerNowPlaying -= TellMissed;
        api.Event.PlayerDisconnect -= Forget;
        api.Event.OnPlayerInteractEntity -= OnPlayerLifts;
        listeners.ForEach(api.Event.UnregisterGameTickListener);
    }

    // ---- Which animals there are ----

    /// <summary>The companions of a player that are in memory.</summary>
    public IEnumerable<CompanionBehavior> Of(string ownerUid) => loaded.Values.Where(companion => companion.Data.OwnerUid == ownerUid);

    public CompanionBehavior? Find(string id) => loaded.GetValueOrDefault(id);

    public void Add(CompanionBehavior companion)
    {
        // After a crash the saved world can hold the same animal in two places. The game starts both, keeps the first and drops the
        // other without a word. That one must not take the place of the real one, or the companion would no longer listen.
        if (loaded.TryGetValue(companion.Data.Id, out var first) && first != companion && first.entity.EntityId == companion.entity.EntityId && api.World.GetEntityById(first.entity.EntityId) == first.entity) return;

        loaded[companion.Data.Id] = companion;

        // Somebody carried it here, so the place where it waited or stood guard is somewhere else.
        if (store.Find(companion.Data.Id)?.Info.Place is CompanionPlace.InTrap or CompanionPlace.InPack && !companion.Data.IsBadlyHurt)
        {
            bool isWithOwner = companion.Owner?.Entity is { } owner && owner.Pos.DistanceTo(companion.entity.Pos) < SharedDistance;
            companion.Obey(isWithOwner ? CompanionOrder.Follow : CompanionOrder.Stay, null);
        }
        Remember(companion, CompanionPlace.Near);
    }

    public void Remove(CompanionBehavior companion, EnumDespawnReason reason)
    {
        // Traps take the animal out of the world and keep it as an item.
        string id = companion.Data.Id;
        if (loaded.GetValueOrDefault(id) != companion) return;
        if (reason != EnumDespawnReason.Death) Remember(companion, reason != EnumDespawnReason.PickedUp ? CompanionPlace.Away : companion.IsGettingIntoPack ? CompanionPlace.InPack : CompanionPlace.InTrap);
        loaded.Remove(id);
    }

    public bool WasReleased(string id) => store.TakeReleased(id);

    /// <summary>It gets another body with the same id right after this.</summary>
    public void Forget(CompanionBehavior companion) => loaded.Remove(companion.Data.Id);

    /// <summary>Its adult body follows right after this with the same id.</summary>
    public void OnGrownUp(CompanionBehavior companion)
    {
        loaded.Remove(companion.Data.Id);
        Tell(companion.Data, "companion-notice-grown", companion.Data.Name);
    }

    public void OnDeath(CompanionBehavior companion)
    {
        loaded.Remove(companion.Data.Id);
        store.Remove(companion.Data.Id);
        Tell(companion.Data, "companion-notice-died", companion.Data.Name);
    }

    public void OnOldAge(CompanionBehavior companion) => companion.entity.Die(EnumDespawnReason.Death, new DamageSource { Source = EnumDamageSource.Internal, Type = EnumDamageType.Injury });

    private void Remember(CompanionBehavior companion, CompanionPlace place)
    {
        var info = InfoOf(companion);
        info.Place = place;
        var position = companion.entity.Pos;
        if (place != CompanionPlace.Near) (info.X, info.Z) = ((int)position.X, (int)position.Z);
        store.Set(new() { OwnerUid = companion.Data.OwnerUid, Info = info, X = position.X, Y = position.Y, Z = position.Z, Bed = companion.BedPlace != null ? CompanionRecord.NameOf(companion.Data.Bed!) : "" });
    }

    /// <summary>A player holds water out to the animal. What it drinks is as much as from a bowl.</summary>
    public void GiveWater(IServerPlayer player, CompanionBehavior companion, ItemSlot slot, BlockLiquidContainerBase container)
    {
        var data = companion.Data;
        if (!DrinkingWater.IsGood(container.GetContent(slot.Itemstack!)!.Collectible.Code))
        {
            Refuse(player, "bowl-bad-water");
            return;
        }
        int wanted = (int)((100 - data[Trait.Water]) / DrinkingWater.PointsPerPortion);
        if (wanted == 0 && data[Trait.Water] < 90) wanted = 1;
        if (wanted == 0)
        {
            Refuse(player, "companion-notthirsty", data.Name);
            return;
        }
        data[Trait.Water] += DrinkingWater.Take(player, slot, container, wanted) * DrinkingWater.PointsPerPortion;
        api.World.PlaySoundAt(new AssetLocation("sounds/effect/water-pour"), companion.entity, null, true, 16);
        Say(player, true, player.Translate("companion-drinks", data.Name, (int)data[Trait.Water]));
    }

    // ---- Taming ----

    /// <summary>A player holds food out to the animal.</summary>
    public void Feed(IServerPlayer player, CompanionBehavior companion, ItemSlot slot)
    {
        var data = companion.Data;
        if (!IsOn)
        {
            Refuse(player, "companion-off");
            return;
        }
        if (data.IsTame)
        {
            if (data[Trait.Food] > 95)
            {
                Refuse(player, "companion-full", data.Name);
                return;
            }
            companion.Eat(slot.Itemstack!);
            if (player.PlayerUID == data.OwnerUid && Now - data.LastFed > 2) companion.Learn(Trait.Trust, 2);
            data.LastFed = Now;
            TakeOne(player, companion, slot);
            return;
        }

        if (store.Of(player.PlayerUID).Count() >= Config.MaxPerPlayer)
        {
            Refuse(player, "companion-toomany", Config.MaxPerPlayer);
            return;
        }

        // Horses and others can belong to somebody without being a companion.
        if (companion.entity.WatchedAttributes.GetTreeAttribute("ownedby")?.GetString("uid") is { } ownerUid && ownerUid != player.PlayerUID)
        {
            Refuse(player, "companion-owned-other");
            return;
        }

        // Whoever begins gets two days in the game until somebody else may go on.
        bool isTamedByOther = data.Taming > 0 && data.OwnerUid != player.PlayerUID;
        if (isTamedByOther && Now - data.LastFed < 48)
        {
            Refuse(player, "companion-taming-other", data.OwnerName);
            return;
        }
        double wait = companion.Species.HoursBetweenMeals - (Now - data.LastFed);
        if (wait > 0)
        {
            Refuse(player, "companion-nothungry", Math.Ceiling(wait));
            return;
        }

        double meal = companion.Species.PortionOf(slot.Itemstack!) / companion.Species.Portion; // Our own food counts more.
        companion.GiveTemperament();
        data.OwnerUid = player.PlayerUID;
        data.OwnerName = player.PlayerName;
        data.LastFed = Now;
        data.CalmUntil = Now + companion.Species.HoursBetweenMeals + 2;
        data.Taming = (isTamedByOther ? 0 : data.Taming) + (float)(100.0 / companion.Species.Meals * Config.TamingSpeed * meal * companion.TamingEase(player.Entity.Controls.Sneak));
        TakeOne(player, companion, slot);
        if (data.Taming >= 99.9) Tame(player, companion);
        else api.SendIngameDiscovery(player, "companion-taming", player.Translate("companion-taming", (int)data.Taming));
    }

    private void TakeOne(IServerPlayer player, CompanionBehavior companion, ItemSlot slot)
    {
        var food = slot.Itemstack?.Clone();
        if (player.WorldData.CurrentGameMode != EnumGameMode.Creative)
        {
            slot.TakeOut(1);
            slot.MarkDirty();
        }
        companion.PlayEat(food);
    }

    public void Tame(IServerPlayer player, CompanionBehavior companion)
    {
        var data = companion.Data;
        var species = companion.Species;
        data.Id = Guid.NewGuid().ToString("N");
        data.OwnerUid = player.PlayerUID;
        data.OwnerName = player.PlayerName;
        data.Name = player.Translate("companion-kind-" + species.Kind);
        data.TamedAt = data.NeedsAt = Now;

        // Nobody knows how old a wild animal is. A pup is young, an adult somewhere in the first third of its life.
        double hoursPerYear = api.World.Calendar.DaysPerYear * api.World.Calendar.HoursPerDay;
        data.BornAt = Now - (species.IsYoung ? 0.05 : 1 + api.World.Rand.NextDouble() * species.MaxYears * 0.25) * hoursPerYear;

        // Pups trust faster, but listen less.
        data[Trait.Food] = 70;
        data[Trait.Water] = 70;
        data[Trait.Energy] = 80;
        data[Trait.Stability] = 100;
        data[Trait.Trust] = species.IsYoung ? 35 : 25;
        data[Trait.Obedience] = species.IsYoung ? 20 : 30;
        data[Trait.Social] = 30;
        data[Trait.Strength] = 10;
        data[Trait.Instinct] = 10;
        data[Trait.Nutrition] = 40;
        data[Trait.Endurance] = 10;
        data[Trait.Agility] = species.IsYoung ? 20 : 10;
        data[Trait.Sense] = 10;
        data[Trait.Activity] = 100;
        companion.GiveTemperament();
        data.RememberLevels(onlyMissing: false);
        companion.CheckPerks(isQuiet: true);
        companion.Obey(CompanionOrder.Follow, null);
        Add(companion);
        Tell(data, "companion-notice-tamed", data.Name);
        if (player.ConnectionState == EnumClientState.Playing) player.SendMessage(GlobalConstants.GeneralChatGroup, player.Translate("companion-notice-temperament", data.Name, player.Translate("companion-temperament-" + data.Temperament.ToString().ToLowerInvariant()), player.Translate($"companion-temperament-{data.Temperament.ToString().ToLowerInvariant()}-hint")), EnumChatType.Notification);
        companion.ShowAround(CompanionBehavior.HeartPacket);
        companion.Become();
    }

    private readonly Dictionary<string, long> nextPetMs = new();

    /// <summary>Everybody may pet it, but it only trusts its owner more.</summary>
    public Answer Pet(IServerPlayer player, CompanionBehavior companion)
    {
        var data = companion.Data;
        if (player.Entity.Pos.DistanceTo(companion.entity.Pos) > PetDistance) return (false, player.Translate("companion-toofar", data.Name));
        if (data.IsBadlyHurt) return (false, player.Translate("companion-hurt", data.Name));
        if (api.World.ElapsedMilliseconds < nextPetMs.GetValueOrDefault(player.PlayerUID)) return (true, "");
        nextPetMs[player.PlayerUID] = api.World.ElapsedMilliseconds + PetEveryMs;
        companion.Enjoy(CompanionBehavior.HeartPacket);
        if (player.PlayerUID != data.OwnerUid) return (true, player.Translate("companion-petted-other", data.Name));

        double wait = HoursBetweenPettings - (Now - data.LastPetted);
        int trust = (int)data[Trait.Trust];
        if (wait > 0) return (true, player.Translate("companion-petted-enough", data.Name, trust, Math.Max(1, (int)Math.Ceiling(wait * 60))));
        data.LastPetted = Now;
        companion.Learn(Trait.Trust, 2);
        companion.Learn(Trait.Social, 1);
        companion.Boredom.Enjoys(15);
        data[Trait.Stability] += 5;
        return (true, player.Translate("companion-petted", data.Name, (int)data[Trait.Trust]));
    }

    // ---- Orders ----

    /// <summary>In the middle of the screen, a refusal in red at the bottom.</summary>
    public void Say(IServerPlayer player, bool success, string text)
    {
        if (text == "") return;
        if (success) api.SendIngameDiscovery(player, "companion-say", text);
        else player.SendIngameError("companion-say", text);
    }

    /// <summary>Something it learned for good.</summary>
    public void OnLevel(CompanionBehavior companion, Trait trait, int level)
    {
        companion.ShowAround(CompanionBehavior.LevelPacket);
        if (companion.Owner is not { ConnectionState: EnumClientState.Playing } owner) return;
        api.World.PlaySoundFor(new AssetLocation("sounds/tutorialstepsuccess"), owner, false, 32, 0.6f);
        Show(owner, owner.Translate("companion-notice-level", companion.Data.Name, owner.Translate("companion-trait-" + trait.ToString().ToLowerInvariant()), owner.Translate("companion-level-" + level)));
    }

    /// <summary>It can do something now that others cannot.</summary>
    public void OnPerk(CompanionBehavior companion, Perk perk)
    {
        companion.ShowAround(CompanionBehavior.LevelPacket);
        if (companion.Owner is not { ConnectionState: EnumClientState.Playing } owner) return;
        api.World.PlaySoundFor(new AssetLocation("sounds/tutorialstepsuccess"), owner, false, 32, 0.6f);
        Show(owner, owner.Translate("companion-notice-perk", companion.Data.Name, owner.Translate("companion-perk-" + perk.Key), owner.Translate($"companion-perk-{perk.Key}-hint")));
    }

    /// <summary>For admins who want to try things out: how much it had to do lately, 0 makes it bored at once.</summary>
    public void SetActivity(CompanionBehavior companion, int points)
    {
        companion.Data[Trait.Activity] = points;
        companion.Boredom.ActSoon();
        Remember(companion, CompanionPlace.Near);
    }

    /// <summary>For admins who want to try things out: sets everything it learns to this value.</summary>
    public void Teach(CompanionBehavior companion, int points)
    {
        foreach (var trait in CompanionData.Learned) companion.Data[trait] = points;
        companion.Data.RememberLevels(onlyMissing: false);
        companion.Data.Perks = 0;
        companion.CheckPerks(isQuiet: true);
        Remember(companion, CompanionPlace.Near);
    }

    // ---- Gear, leash and pet backpack ----

    /// <summary>Whether this player may hold its leash.</summary>
    public bool MayLead(CompanionBehavior companion, IServerPlayer player) => companion.Data.OwnerUid == player.PlayerUID || Hears(companion, player);

    /// <summary>The owner clicks the animal with a collar or a bag in the hand.</summary>
    public void PutOn(IServerPlayer player, CompanionBehavior companion, ItemSlot hand)
    {
        var data = companion.Data;
        if (data.OwnerUid != player.PlayerUID)
        {
            Refuse(player, "companion-gear-owner", data.Name);
            return;
        }
        var info = GearInfo.Of(hand.Itemstack);
        if (!companion.Species.CanWear(info))
        {
            var species = companion.Species;
            Refuse(player, species.Mount == MountKind.Game ? "companion-gear-game" : species.IsYoung ? "companion-gear-young" : info.Place == GearPlace.Saddle ? "companion-gear-notrideable" : "companion-gear-small", data.Name);
            return;
        }
        var slot = companion.Gear.Inventory[CompanionGear.SlotOf(info.Place)];
        if (!slot.Empty && !companion.Gear.IsBagEmpty && info.Place == GearPlace.Bag)
        {
            Refuse(player, "companion-gear-full", data.Name);
            return;
        }

        // What it wore until now goes back to the player.
        var old = slot.Itemstack;
        string name = hand.GetStackName();
        slot.Itemstack = hand.TakeOut(1);
        slot.MarkDirty();
        hand.MarkDirty();
        if (old != null && !player.InventoryManager.TryGiveItemstack(old, true)) api.World.SpawnItemEntity(old, player.Entity.Pos.XYZ);
        api.World.PlaySoundAt(new AssetLocation("sounds/player/clothrepair"), companion.entity, null, true, 12);
        Say(player, true, player.Translate("companion-gear-on", data.Name, name));
    }

    private Answer NotHere(IServerPlayer player, string id)
    {
        var info = store.Find(id)?.Info;
        return (false, player.Translate(info?.Place == CompanionPlace.InPack ? "companion-carry-inside" : "companion-away", info?.Name ?? "?"));
    }

    /// <summary>For the menu: into the pack, or out of it.</summary>
    private Answer Carry(IServerPlayer player, string id)
    {
        if (Find(id) is { } companion) return TryCarry(player, companion, null);
        var pack = SlotsOf(player).FirstOrDefault(slot => ItemPetBackpack.HasAnimal(slot.Itemstack) && ItemPetBackpack.IdIn(slot.Itemstack!) == id);
        if (pack == null) return (false, player.Translate("companion-away", store.Find(id)?.Info.Name ?? "?"));
        return TryLetOut(player, pack, player.Entity.Pos.AheadCopy(1.2).XYZ);
    }

    /// <summary>With the pack in the hand.</summary>
    public void Carry(IServerPlayer player, CompanionBehavior companion, ItemSlot hand)
    {
        var (success, text) = TryCarry(player, companion, hand);
        Say(player, success, text);
    }

    /// <summary>All places in which a pack can be.</summary>
    private static IEnumerable<ItemSlot> SlotsOf(IServerPlayer player)
        => new[] { GlobalConstants.backpackInvClassName, GlobalConstants.hotBarInvClassName }.SelectMany(name => player.InventoryManager.GetOwnInventory(name) ?? Enumerable.Empty<ItemSlot>());

    /// <param name="hand">The slot with the pack. Null to look for one.</param>
    private Answer TryCarry(IServerPlayer player, CompanionBehavior companion, ItemSlot? hand)
    {
        var data = companion.Data;
        Answer Say(bool success, string key) => (success, player.Translate(key, data.Name));
        if (!IsOn) return Say(false, "companion-off");
        if (data.OwnerUid != player.PlayerUID) return Say(false, "companion-gear-owner");
        if (!companion.Species.FitsIntoBackpack) return Say(false, "companion-carry-large");
        if (player.Entity.Pos.Dimension != companion.entity.Pos.Dimension || player.Entity.Pos.DistanceTo(companion.entity.Pos) > CompanionGear.Reach) return Say(false, "companion-carry-far");

        bool IsEmptyPack(ItemSlot slot) => slot.Itemstack?.Collectible is ItemPetBackpack && !ItemPetBackpack.HasAnimal(slot.Itemstack);
        var pack = hand != null && IsEmptyPack(hand) ? hand : SlotsOf(player).FirstOrDefault(IsEmptyPack);
        if (pack == null) return Say(false, "companion-carry-nopack");
        if (pack is not ItemSlotBackpack)
        {
            // A full pack is worn, so it needs one of the places for backpacks.
            var back = player.InventoryManager.GetOwnInventory(GlobalConstants.backpackInvClassName)?.FirstOrDefault(slot => slot is ItemSlotBackpack && slot.Empty);
            if (back == null) return Say(false, "companion-carry-noplace");
            back.Itemstack = pack.TakeOut(1);
            pack.MarkDirty();
            pack = back;
        }
        companion.Leash.Untie();
        companion.Work.Stop();
        companion.IsGettingIntoPack = true;
        ItemPetBackpack.PutIn(pack, companion);
        api.World.PlaySoundAt(new AssetLocation("sounds/player/clothrepair"), player.Entity, null, true, 12);
        return Say(true, "companion-carry-in");
    }

    public void LetOut(IServerPlayer player, ItemSlot pack, Vec3d place)
    {
        var (success, text) = TryLetOut(player, pack, place);
        Say(player, success, text);
    }

    private Answer TryLetOut(IServerPlayer player, ItemSlot pack, Vec3d place)
    {
        string name = store.Find(ItemPetBackpack.IdIn(pack.Itemstack!))?.Info.Name ?? "?";
        bool isOut = ItemPetBackpack.LetOut(pack, player.Entity, place) || ItemPetBackpack.LetOut(pack, player.Entity, player.Entity.Pos.XYZ);
        return (isOut, player.Translate(isOut ? "companion-carry-out" : "companion-carry-noroom", name));
    }

    // ---- Playing ----

    /// <summary>It brought the stick back and lays it in front of its owner.</summary>
    private void LayDown(CompanionBehavior companion, ItemStack stick, EntityPlayer person)
    {
        var data = companion.Data;
        var (here, owner) = (companion.entity.Pos.XYZ, person.Pos.XYZ);
        api.World.SpawnItemEntity(stick, new Vec3d((here.X + 2 * owner.X) / 3, owner.Y + 0.25, (here.Z + 2 * owner.Z) / 3), new Vec3d());
        companion.Work.Stop();
        data[Trait.Energy] -= 1.5f;
        companion.Boredom.Enjoys(35);
        if (Now - data.LastPlayed < HoursBetweenGames) return;
        data.LastPlayed = Now;
        companion.ShowAround(CompanionBehavior.HeartPacket);
        companion.Learn(Trait.Trust, companion.Character.GainsFromGames);
        companion.Learn(Trait.Obedience, 1);
        companion.Learn(Trait.Agility, companion.Character.GainsFromGames);
        companion.Learn(Trait.Endurance, 0.5);
    }

    /// <summary>The owner always. Others only if the owner allowed it and the animal trusts people enough.</summary>
    private bool Hears(CompanionBehavior companion, IServerPlayer player)
    {
        var data = companion.Data;
        if (data.OwnerUid == player.PlayerUID) return true;
        if (data[Trait.Trust] < TrustToShare) return false;
        return data.Sharing == CompanionSharing.Everybody || (data.Sharing == CompanionSharing.Guild && GuildLink.AreInSameGuild(api, data.OwnerUid, player.PlayerUID));
    }

    private void OnRequest(IServerPlayer player, CompanionRequest request)
    {
        var (success, text) = Run(player, request);
        channel!.SendPacket(new CompanionReply { Success = success, Text = text }, player);
        SendTo(player);
    }

    /// <summary>Does what a player chose in the menu, in the window or with a command.</summary>
    public Answer Run(IServerPlayer player, CompanionRequest request)
    {
        if (!IsOn) return (false, player.Translate("companion-off"));
        if (request.Action >= CompanionAction.Rename) return Manage(player, request);

        if (request.Action == CompanionAction.Carry)
        {
            if (request.Id == "") return (false, player.Translate("companion-carry-one"));
            return store.Find(request.Id)?.OwnerUid == player.PlayerUID ? Carry(player, request.Id) : (false, player.Translate("companion-none"));
        }

        if (request.Id != "")
        {
            if (Find(request.Id) is { } one && Hears(one, player)) return Order(player, one, request);
            return NotHere(player, request.Id);
        }

        var all = Of(player.PlayerUID).ToList();
        if (all.Count == 0) return (false, player.Translate(store.Of(player.PlayerUID).Any() ? "companion-all-away" : "companion-none"));
        var answers = all.Select(companion => Order(player, companion, request)).ToList();
        return (answers.Exists(answer => answer.Success), string.Join("\n", answers.Select(answer => answer.Text)));
    }

    private Answer Order(IServerPlayer player, CompanionBehavior companion, CompanionRequest request)
    {
        var data = companion.Data;
        Answer Say(bool success, string key) => (success, player.Translate(key, data.Name));

        if (data.IsBadlyHurt) return Say(false, "companion-hurt");
        if (data.IsWaitingAsleep) return (false, player.Translate("companion-asleep", data.Name, data.OwnerName));
        if (request.Action == CompanionAction.Pet) return Pet(player, companion);
        if (companion.entity.Pos.Dimension != player.Entity.Pos.Dimension || companion.entity.Pos.DistanceTo(player.Entity.Pos) > HearingDistance) return Say(false, "companion-toofar");
        if (request.Action == CompanionAction.Home && companion.BedPlace == null) return Say(false, "companion-nobed");

        BlockPos? place = null;
        if (request.Action == CompanionAction.Come) place = player.Entity.Pos.AsBlockPos;
        if (request.Action == CompanionAction.GoTo)
        {
            var target = new Vec3d(request.X, request.Y, request.Z);
            if (!(player.Entity.Pos.DistanceTo(target) <= HearingDistance)) return Say(false, "companion-toofar"); // Also refuses values that are not numbers.
            place = target.AsBlockPos;
            place.dimension = player.Entity.Pos.Dimension;
        }
        if (request.Action == CompanionAction.StopWork)
        {
            if (!companion.Work.IsActive) return Say(false, "companion-work-none");
            companion.Work.Stop();
            return Say(true, "companion-order-stopwork");
        }
        bool isWork = request.Action is CompanionAction.Search or CompanionAction.Dig or CompanionAction.Hunt or CompanionAction.Gather or CompanionAction.Track;
        if (isWork && WhyNotWork(companion, request.Action) is { } reason) return (false, player.Translate(reason, data.Name, CompanionWork.SenseToTrack));

        // What it should look for: what stands in the order, otherwise what its owner chose in the window.
        var wanted = request.Value > 0 && Enum.IsDefined((FindKind)request.Value) ? (FindKind)request.Value : data.LooksFor;
        if (request.Action is CompanionAction.Search or CompanionAction.Gather && !companion.Species.CanSeek(wanted)) return CannotSeek(player, companion, wanted);

        // Berries, resin and ore one by one only after it learned to, otherwise it brings whatever it finds.
        if (request.Action == CompanionAction.Gather && !wanted.IsSpecial() && !companion.Has(PerkId.CuriousPaws)) wanted = FindKind.Anything;

        // On a leash it can only wait and watch. Whoever holds the leash is followed anyway.
        if (companion.Leash.Middle != null && request.Action is not (CompanionAction.Stay or CompanionAction.Guard)) return Say(false, companion.Leash.IsTied ? "companion-leash-tied" : "companion-leash-held");
        if (!companion.Obeys()) return Say(false, "companion-disobeys");
        if (isWork)
        {
            switch (request.Action)
            {
                case CompanionAction.Search: companion.Work.Search(wanted); break;
                case CompanionAction.Dig: companion.Work.Dig(); break;
                case CompanionAction.Hunt: companion.Work.Hunt(null); break;
                case CompanionAction.Track: companion.Work.Track(); break;
                default: companion.Work.Gather(wanted); break;
            }
            Remember(companion, CompanionPlace.Near);
            return Say(true, "companion-order-" + request.Action.ToString().ToLowerInvariant());
        }

        // Only its owner is followed, everybody else can still call it.
        var order = request.Action switch
        {
            CompanionAction.Follow => CompanionOrder.Follow,
            CompanionAction.Guard => CompanionOrder.Guard,
            CompanionAction.Home => CompanionOrder.Home,
            CompanionAction.Roam => CompanionOrder.Roam,
            _ => CompanionOrder.Stay
        };
        if (order == CompanionOrder.Follow && player.PlayerUID != data.OwnerUid) return Say(false, "companion-follows-owner");
        companion.Obey(order, place);
        Remember(companion, CompanionPlace.Near);
        return Say(true, "companion-order-" + request.Action.ToString().ToLowerInvariant());
    }

    private static Answer CannotSeek(IServerPlayer player, CompanionBehavior companion, FindKind kind)
        => (false, player.Translate("companion-seek-cannot", companion.Data.Name, player.Translate("companion-lookfor-" + kind.ToString().ToLowerInvariant())));

    /// <summary>The key of the reason, or null if it can work.</summary>
    private string? WhyNotWork(CompanionBehavior companion, CompanionAction action)
    {
        if (!Config.Work) return "companion-work-off";
        if (companion.Species.IsYoung) return "companion-work-young";
        if (companion.Data[Trait.Energy] < CompanionWork.EnergyNeeded) return "companion-work-tired";
        if (action == CompanionAction.Track && companion.Data[Trait.Sense] < CompanionWork.SenseToTrack) return "companion-track-sense";
        return action == CompanionAction.Hunt && !companion.Species.CanHunt ? "companion-work-nohunter" : null;
    }

    // ---- Work ----

    /// <summary>Something a companion wants to say about its work.</summary>
    /// <param name="words">What follows the name in the text, in the language of the owner.</param>
    public void Report(CompanionBehavior companion, string key, System.Func<string, object[]>? words = null)
    {
        if (companion.Owner is { ConnectionState: EnumClientState.Playing } owner) Show(owner, owner.Translate(key, [companion.Data.Name, .. words?.Invoke(owner.LanguageCode) ?? []]));
    }

    /// <summary>Says what it found and where, seen from the owner.</summary>
    /// <param name="isQuiet">Only in the chat.</param>
    public void ReportFind(CompanionBehavior companion, Find find, bool isQuiet, string key = "companion-find")
    {
        if (companion.Owner is not { ConnectionState: EnumClientState.Playing, Entity: { } person } owner) return;
        double x = find.Place.X - person.Pos.X, z = find.Place.Z - person.Pos.Z;
        string where = owner.Translate("companion-direction-" + DirectionOf(x, z));
        string text = owner.Translate(key, companion.Data.Name, find.NameIn(owner.LanguageCode), (int)Math.Round(Math.Sqrt(x * x + z * z)), where);
        if (isQuiet) owner.SendMessage(GlobalConstants.GeneralChatGroup, text, EnumChatType.Notification);
        else Show(owner, text);
    }

    /// <summary>North is where z gets smaller.</summary>
    public static string DirectionOf(double x, double z)
    {
        string[] names = ["n", "ne", "e", "se", "s", "sw", "w", "nw"];
        return names[GameMath.Mod((int)Math.Round(Math.Atan2(x, -z) / (Math.PI / 4)), 8)];
    }

    /// <summary>Gives the owner what the companion has in its mouth, or lays it at their feet.</summary>
    public void HandOver(CompanionBehavior companion)
    {
        if (companion.Data.Carried is not { } carried || companion.Owner is not { Entity: { } person } owner) return;
        if (person.Pos.DistanceTo(companion.entity.Pos) > PetDistance) return;
        companion.Data.Carried = null;
        if (companion.Work.Kind == WorkKind.Play)
        {
            LayDown(companion, carried, person);
            return;
        }
        if (!owner.InventoryManager.TryGiveItemstack(carried, true) && carried.StackSize > 0) api.World.SpawnItemEntity(carried, person.Pos.XYZ.Add(0, 0.2, 0));
        api.World.PlaySoundAt(new AssetLocation("sounds/player/collect"), companion.entity, null, true, 12);
        companion.Learn(Trait.Trust, 0.3);
    }

    public bool PlaceDung(CompanionBehavior companion)
        => api.World.PlayerByUid(companion.Data.OwnerUid) is { } owner && !(companion.BedPlace is { } bed && bed.DistanceTo(companion.entity.Pos.XYZ) < 2) && Dung.Place(companion.entity, owner, isKnown: true);

    // ---- Dead animals ----

    /// <summary>A player sneaks and clicks a dead animal with an empty hand.</summary>
    private void OnPlayerLifts(Entity entity, IPlayer byPlayer, ItemSlot slot, Vec3d hitPosition, int mode, ref EnumHandling handling)
    {
        if (mode != (int)EnumInteractMode.Interact || !IsOn || Config.CarryWeight <= 0 || byPlayer is not IServerPlayer { Entity: { } person } player || !person.Controls.ShiftKey || !ItemCarcass.IsWhole(entity)) return;
        if (slot is not { Empty: true } || slot != player.InventoryManager.ActiveHotbarSlot) return;
        handling = EnumHandling.PreventSubsequent;
        if (entity.Properties.Weight > Config.CarryWeight)
        {
            Refuse(player, "carcass-tooheavy");
            return;
        }
        if (ItemCarcass.PickUp(entity) is not { } body) return;
        slot.Itemstack = body;
        slot.MarkDirty();
        api.World.PlaySoundAt(new AssetLocation("sounds/player/collect"), person, null, true, 12);
    }

    /// <summary>Whether a companion can bring this to its owner.</summary>
    public bool CanBring(Entity prey) => ItemCarcass.IsWhole(prey) && prey.Properties.Weight <= Math.Min(Config.CarryWeight, ItemCarcass.LightUpTo);

    // ---- Pings ----

    /// <summary>TRKS Essentials sends this for every ping in the world. Two at the same place are an order.</summary>
    private void OnPing(string eventName, ref EnumHandling handling, IAttribute data)
    {
        if (!IsOn || !Config.PingSends || data is not ITreeAttribute ping || api.World.PlayerByUid(ping.GetString("uid")) is not IServerPlayer { Entity: { Alive: true } person } player) return;
        var place = new Vec3d(ping.GetDouble("x"), ping.GetDouble("y"), ping.GetDouble("z"));
        if (!pings.IsSecond(player.PlayerUID, place, api.World.ElapsedMilliseconds)) return;
        var all = Of(player.PlayerUID).Where(companion => companion.entity.Pos.Dimension == person.Pos.Dimension).OrderBy(companion => companion.entity.Pos.DistanceTo(person.Pos)).ToList();
        if (all.Count == 0) return; // They only showed something to their friends.
        var (success, text) = SendTo(player, all, place);
        if (success) api.SendIngameDiscovery(player, "companion-ping", text);
        else player.SendIngameError("companion-ping", text);
    }

    private Answer SendTo(IServerPlayer player, List<CompanionBehavior> all, Vec3d place)
    {
        // A wild creature: attack. Something that can be carried: fetch. Anything else: go there.
        var victim = place.Y < BlockPos.DimensionBoundary ? api.World.GetNearestEntity(place, 2.5f, 2.5f, other => CompanionSenses.IsAnimal(other) && other.GetBehavior<CompanionBehavior>()?.Data.IsTame != true) : null;
        var companion = all.Find(one => !one.Data.IsBadlyHurt && (victim == null || one.Species.Damage > 0)) ?? all[0];
        Answer Say(bool success, string key) => (success, player.Translate(key, companion.Data.Name));
        var thing = victim == null && !companion.Species.IsYoung && Config.Work ? companion.Senses.ToCarryAt(place, player) : null;
        if (victim == null && thing == null) return Order(player, companion, new() { Action = CompanionAction.GoTo, X = place.X, Y = place.Y + 0.01, Z = place.Z });

        if (companion.Data.IsBadlyHurt) return Say(false, "companion-hurt");
        if (companion.entity.Pos.DistanceTo(player.Entity.Pos) > HearingDistance || companion.entity.Pos.DistanceTo(place) > HearingDistance) return Say(false, "companion-toofar");
        if (companion.Data[Trait.Energy] < CompanionWork.EnergyNeeded) return Say(false, "companion-work-tired");
        if (victim != null && companion.Species.Damage <= 0) return Say(false, companion.Species.IsYoung ? "companion-work-young" : "companion-work-peaceful");
        if (victim != null && !companion.Senses.MayHunt(victim)) return Say(false, "companion-ping-protected");
        if (companion.Leash.Middle != null) return Say(false, companion.Leash.IsTied ? "companion-leash-tied" : "companion-leash-held");
        if (!companion.Obeys()) return Say(false, "companion-disobeys");
        if (victim != null) companion.Work.Hunt(victim);
        else companion.Work.Fetch(thing!);
        return Say(true, victim != null ? "companion-ping-attack" : "companion-ping-fetch");
    }

    /// <summary>Name, sharing and letting go. These also work for animals far away, except for the name.</summary>
    private Answer Manage(IServerPlayer player, CompanionRequest request)
    {
        if (store.Find(request.Id) is not { } record || record.OwnerUid != player.PlayerUID) return (false, player.Translate("companion-none"));
        var companion = Find(request.Id);
        string name = companion?.Data.Name ?? record.Info.Name;
        if (request.Action == CompanionAction.Release)
        {
            loaded.Remove(request.Id);
            if (companion == null) store.Release(request.Id);
            else
            {
                store.Remove(request.Id);
                companion.SetFree();
            }
            return (true, player.Translate("companion-released", name));
        }

        if (companion == null) return NotHere(player, request.Id);
        if (request.Action == CompanionAction.Rename)
        {
            // The game reads < and > in names as formatting.
            string newName = new string((request.Text ?? "").Where(letter => !char.IsControl(letter) && letter is not ('<' or '>')).ToArray()).Trim();
            if (newName.Length is 0 or > MaxNameLength) return (false, player.Translate("companion-name-length", MaxNameLength));
            companion.Data.Name = newName;
            Remember(companion, CompanionPlace.Near);
            return (true, player.Translate("companion-renamed", newName));
        }

        if (request.Action == CompanionAction.LookFor)
        {
            if (!Enum.IsDefined((FindKind)request.Value)) return (false, player.Translate("companion-none"));
            if (!companion.Species.CanSeek((FindKind)request.Value)) return CannotSeek(player, companion, (FindKind)request.Value);
            companion.Data.LooksFor = (FindKind)request.Value;
            Remember(companion, CompanionPlace.Near);
            return (true, player.Translate("companion-lookfor-done", name, player.Translate("companion-lookfor-" + companion.Data.LooksFor.ToString().ToLowerInvariant())));
        }

        var sharing = (CompanionSharing)request.Value;
        if (!Enum.IsDefined(sharing)) return (false, player.Translate("companion-none"));
        if (sharing == CompanionSharing.Guild && !GuildLink.IsThere(api)) return (false, player.Translate("companion-share-noguilds"));
        if (sharing != CompanionSharing.Nobody && companion.Data[Trait.Trust] < TrustToShare) return (false, player.Translate("companion-share-trust", name, TrustToShare));
        companion.Data.Sharing = sharing;
        Remember(companion, CompanionPlace.Near);
        return (true, player.Translate("companion-share-" + sharing.ToString().ToLowerInvariant() + "-done", name));
    }

    /// <summary>A click on a sleeping place gives it to the next companion of the player.</summary>
    public void ChooseBed(IServerPlayer player, BlockPos place)
    {
        var next = Of(player.PlayerUID).Where(companion => companion.entity.Pos.DistanceTo(place.ToVec3d()) < SharedDistance).OrderBy(companion => companion.Data.Bed != null).FirstOrDefault(companion => !place.Equals(companion.Data.Bed));
        if (next == null)
        {
            var sleeper = Of(player.PlayerUID).FirstOrDefault(companion => place.Equals(companion.Data.Bed));
            Refuse(player, sleeper == null ? "companion-bed-nobody" : "companion-bed-already", sleeper?.Data.Name ?? "");
            return;
        }
        next.Data.Bed = place.Copy();
        Remember(next, CompanionPlace.Near);
        api.SendIngameDiscovery(player, "companion-bed", player.Translate("companion-bed-chosen", next.Data.Name));
    }

    /// <summary>Somebody sleeps there, and this player is not one of the owners. Gives the name of the owner.</summary>
    /// <param name="player">Null for explosions.</param>
    private string? WhoseBed(BlockPos place, IServerPlayer? player)
    {
        if (!IsOn || !Config.OfflineProtection || api.World.BlockAccessor.GetBlock(place) is not BlockCompanionBed) return null;
        var sleepers = store.SleepingAt(place).ToList();
        return sleepers.Count == 0 || sleepers.Exists(record => record.OwnerUid == player?.PlayerUID) ? null : sleepers[0].Info.OwnerName;
    }

    public bool IsSafeFromExplosions(BlockPos place) => WhoseBed(place, null) != null;

    /// <summary>Other players cannot break the sleeping place of a companion, nor the ground below it, because then it would fall. Admins can.</summary>
    private void OnBreakBlock(IServerPlayer player, BlockSelection selection, ref float dropQuantityMultiplier, ref EnumHandling handling)
    {
        if (player == null || selection == null || (WhoseBed(selection.Position, player) ?? WhoseBed(selection.Position.UpCopy(), player)) is not { } owner || player.HasPrivilege(Privilege.controlserver)) return;
        handling = EnumHandling.PreventSubsequent;
        api.World.BlockAccessor.MarkBlockDirty(selection.Position);
        Refuse(player, "companion-bed-protected", owner);
    }

    // ---- Who is in the game ----

    private double lastRefresh = -1;

    /// <summary>How long a player has been in the game since we count it, in hours of the game. Without the time with /afk, so their companions need nothing meanwhile.</summary>
    public double OwnerHours(string uid) => store.OwnerHours(uid);

    private void CountOwnerHours()
    {
        double passed = lastRefresh < 0 ? 0 : Math.Max(0, Now - lastRefresh);
        lastRefresh = Now;
        foreach (var player in api.World.AllOnlinePlayers.OfType<IServerPlayer>().Where(player => player.ConnectionState == EnumClientState.Playing && !AfkLink.IsAfk(api, player.PlayerUID))) store.AddOwnerHours(player.PlayerUID, passed);
    }

    // ---- Fights ----

    private void OnPlayerHits(Entity entity, IPlayer player, ItemSlot slot, Vec3d hitPosition, int mode, ref EnumHandling handling)
    {
        if (mode != (int)EnumInteractMode.Attack || entity is EntityPlayer or not EntityAgent) return;
        fights[player.PlayerUID] = (entity.EntityId, api.World.ElapsedMilliseconds + FightMs);

        // At once, because a fleeing animal is soon too far away.
        foreach (var companion in Of(player.PlayerUID).ToList()) companion.Mind.LookAround();
    }

    /// <summary>Whether the owner hit this creature a moment ago.</summary>
    public bool IsFightOf(string ownerUid, Entity other)
        => fights.TryGetValue(ownerUid, out var fight) && fight.EntityId == other.EntityId && api.World.ElapsedMilliseconds < fight.UntilMs;

    /// <summary>Tells the owner about a danger, but not again and again.</summary>
    public void WarnAbout(CompanionBehavior companion, Entity threat)
    {
        long now = api.World.ElapsedMilliseconds;
        if (now < nextWarningMs.GetValueOrDefault(companion.Data.Id) || IsFightOf(companion.Data.OwnerUid, threat)) return;
        nextWarningMs[companion.Data.Id] = now + WarnAgainMs;
        if (companion.Owner is { } owner) Tell(companion.Data, "companion-notice-threat", companion.Data.Name, Lang.GetL(owner.LanguageCode, threat.Code.Domain + ":item-creature-" + threat.Code.Path));
    }

    /// <summary>For the perk GuardiansVigil: says where the danger is before it attacks.</summary>
    public void WarnEarly(CompanionBehavior companion, Entity danger)
    {
        long now = api.World.ElapsedMilliseconds;
        if (now < nextWarningMs.GetValueOrDefault(companion.Data.Id) || IsFightOf(companion.Data.OwnerUid, danger)) return;
        nextWarningMs[companion.Data.Id] = now + WarnAgainMs;
        ReportFind(companion, new Find(FindKind.Danger, danger, null, TrksCompanions.Find.NameKeyOf(danger)), isQuiet: false, "companion-notice-vigil");
    }

    public void OnBadlyHurt(CompanionBehavior companion)
        => Tell(companion.Data, companion.BedPlace != null ? "companion-notice-hurt" : "companion-notice-hurt-nobed", companion.Data.Name, Math.Ceiling(companion.RecoveryHours));

    /// <summary>A companion expects young ones.</summary>
    public void OnExpecting(CompanionBehavior companion) => Tell(companion.Data, "companion-notice-expecting", companion.Data.Name);

    public void OnBorn(CompanionBehavior mother, int children)
    {
        mother.ShowAround(CompanionBehavior.HeartPacket);
        Tell(mother.Data, children == 1 ? "companion-notice-born-one" : "companion-notice-born", mother.Data.Name, children);
    }

    public void OnRecovered(CompanionBehavior companion) => Tell(companion.Data, "companion-notice-recovered", companion.Data.Name);

    // ---- Teleports ----

    /// <summary>All TRKS mods send this right before they move a player.</summary>
    private void OnTeleport(string eventName, ref EnumHandling handling, IAttribute data)
    {
        if (!IsOn || (data as StringAttribute)?.value is not { } uid || api.World.PlayerByUid(uid) is not IServerPlayer owner) return;
        bool IsLed(CompanionBehavior companion) => companion.Leash.Leader == owner.Entity;
        var followers = Of(uid).Where(companion => (companion.Data.Order == CompanionOrder.Follow || IsLed(companion)) && !companion.Data.IsBadlyHurt).ToList();
        foreach (var companion in followers)
        {
            // Tied to a fence it stays there. Who leads it takes it along.
            bool comesAlong = !companion.Leash.IsTied && Config.TravelAlong && companion.entity.Pos.Dimension == owner.Entity.Pos.Dimension && companion.entity.Pos.DistanceTo(owner.Entity.Pos) <= Config.TravelDistance;
            if (!comesAlong)
            {
                LeaveBehind(companion);
                continue;
            }

            // A moment later, when the owner is there. The rope would not reach that far.
            if (IsLed(companion)) companion.Obey(CompanionOrder.Follow, null);
            companion.Leash.Untie();
            companion.IsTravelling = true;
            api.Event.RegisterCallback(_ =>
            {
                companion.IsTravelling = false;
                if (companion.entity.Alive && owner.Entity is { Alive: true } player) companion.JumpTo(player.Pos.XYZ);
            }, 300);
        }
    }

    private void LeaveBehind(CompanionBehavior companion)
    {
        companion.Obey(CompanionOrder.Stay, null);
        Tell(companion.Data, "companion-notice-behind", companion.Data.Name);
    }

    // ---- At a trader ----

    private const int TraderNoticeMs = 120000;
    private readonly Dictionary<string, long> nextTraderNoticeMs = new();

    /// <summary>The ground that the world made for a trader, if this place is on it. Claims of players do not count, whatever they are called.</summary>
    public LandClaim? TraderAt(BlockPos place)
        => api.World.Claims.Get(place)?.FirstOrDefault(claim => string.IsNullOrEmpty(claim.OwnedByPlayerUid) && claim.OwnedByPlayerGroupUid == 0 && claim.LastKnownOwnerName?.Contains("trader", StringComparison.OrdinalIgnoreCase) == true);

    /// <summary>Says why it does not come along, but not each time somebody walks around at the edge.</summary>
    public void TellWaitsOutside(CompanionBehavior companion)
    {
        long now = api.World.ElapsedMilliseconds;
        if (now < nextTraderNoticeMs.GetValueOrDefault(companion.Data.Id)) return;
        nextTraderNoticeMs[companion.Data.Id] = now + TraderNoticeMs;
        if (companion.Owner is { ConnectionState: EnumClientState.Playing } owner) Say(owner, true, owner.Translate("companion-notice-outside", companion.Data.Name));
    }

    // ---- Traps on the map ----

    /// <summary>Somebody set up a live trap.</summary>
    public void AddTrap(BlockPos place, string ownerUid)
    {
        if (place.dimension != 0) return;
        store.Traps.RemoveAll(trap => trap.Place.Equals(place));
        store.Traps.Add(new() { OwnerUid = ownerUid, X = place.X, Y = place.Y, Z = place.Z });
        CheckTraps();
    }

    /// <summary>Traps that are gone leave the map, no matter how. In areas that are not loaded nothing changes.</summary>
    private void CheckTraps()
    {
        store.Traps.RemoveAll(trap => api.World.BlockAccessor.GetChunkAtBlockPos(trap.Place) != null && api.World.BlockAccessor.GetBlock(trap.Place) is not BlockLiveTrap);
        foreach (var trap in store.Traps)
        {
            if (api.World.BlockAccessor.GetBlockEntity<BlockEntityAnimalTrap>(trap.Place) is { } found) trap.HasAnimal = found.TrapState == EnumTrapState.Trapped;
        }
    }

    // ---- What players see ----

    private void Refresh()
    {
        CountOwnerHours();
        foreach (var companion in loaded.Values.ToList())
        {
            // It lost its owner, for example because they rode away.
            if (companion.Data.Order == CompanionOrder.Follow && !companion.Data.IsBadlyHurt && companion.Owner?.Entity is { } owner && owner.Pos.DistanceTo(companion.entity.Pos) > LostDistance && !companion.IsJumping) LeaveBehind(companion);
            Remember(companion, CompanionPlace.Near);
            if (IsOn) Dung.SmellAt(companion);
        }
        CheckTraps();
        foreach (var player in api.World.AllOnlinePlayers.OfType<IServerPlayer>()) SendTo(player);
    }

    private void SendTo(IServerPlayer player)
    {
        if (player is not { ConnectionState: EnumClientState.Playing, Entity: not null }) return;
        byte[] data = SerializerUtil.Serialize(ListFor(player));
        if (lastSent.TryGetValue(player.PlayerUID, out var last) && data.AsSpan().SequenceEqual(last)) return;
        lastSent[player.PlayerUID] = data;
        channel!.SendPacket(ListFor(player), player);
    }

    public CompanionList ListFor(IServerPlayer player)
    {
        var list = new CompanionList { CanPlay = IsOn && Config.Play, ShowsOnMap = IsOn && Config.ShowOnMap, IsOn = IsOn, CanCarryDead = IsOn && Config.CarryWeight > 0, MaxPerPlayer = Config.MaxPerPlayer, CanWork = Config.Work, CanShareWithGuild = GuildLink.IsThere(api) };
        if (IsOn && Config.ShowTrapsOnMap) list.Traps = store.Traps.Where(trap => trap.OwnerUid == player.PlayerUID).ToList();
        foreach (var record in store.Of(player.PlayerUID).OrderBy(record => record.Info.Id))
        {
            record.Info.IsMine = true;
            list.Companions.Add(record.Info);
        }
        foreach (var companion in loaded.Values.Where(companion => companion.Data.OwnerUid != player.PlayerUID && Hears(companion, player) && companion.entity.Pos.DistanceTo(player.Entity.Pos) < SharedDistance))
        {
            list.Companions.Add(InfoOf(companion));
        }
        return list;
    }

    private CompanionInfo InfoOf(CompanionBehavior companion)
    {
        var data = companion.Data;
        return new CompanionInfo
        {
            Id = data.Id,
            Name = data.Name,
            Kind = companion.Species.Kind,
            IsYoung = companion.Species.IsYoung,
            Order = data.Order,
            Sharing = data.Sharing,
            Health = (int)Math.Ceiling(companion.HealthShare * 100),
            HurtHours = data.IsBadlyHurt ? Math.Max(1, (int)Math.Ceiling(data.HurtUntil - Now)) : 0,
            Traits = Enum.GetValues<Trait>().Select(trait => CompanionData.Learned.Contains(trait) ? (int)data[trait] : (int)Math.Round(data[trait])).ToList(), // A level counts when it is really reached.
            OwnerName = data.OwnerName,
            HasBed = companion.BedPlace != null,
            Age = (int)(companion.AgeInYears * 10),
            Work = companion.Work.Kind,
            LooksFor = data.LooksFor,
            WaitsOutside = companion.Mind.IsWaitingOutside,
            IsBored = companion.Boredom.IsBored,
            CanHunt = companion.Species.CanHunt,
            Seeks = companion.Species.Seeks.ToList(),
            EntityId = companion.entity.EntityId,
            CanBeCarried = companion.Species.FitsIntoBackpack,
            Temperament = data.Temperament,
            Perks = companion.Species.Perks.Select(perk => (int)perk.Id).ToList(),
            LearnedPerks = companion.Species.Perks.Where(perk => companion.Has(perk.Id)).Sum(perk => perk.Bit),

            // Not every step, because each change goes to the player. Near animals are drawn where the game shows them anyway.
            X = (int)Math.Floor(companion.entity.Pos.X / MapStep) * MapStep + MapStep / 2,
            Z = (int)Math.Floor(companion.entity.Pos.Z / MapStep) * MapStep + MapStep / 2,
            Dimension = companion.entity.Pos.Dimension
        };
    }

    private void Forget(IServerPlayer player)
    {
        lastSent.Remove(player.PlayerUID);
        fights.Remove(player.PlayerUID);
        pings.Forget(player.PlayerUID);
        nextPetMs.Remove(player.PlayerUID);
    }

    // ---- Notices ----

    /// <summary>To the owner, now or when they are back.</summary>
    private void Tell(CompanionData data, string key, params object[] words)
    {
        if (api.World.PlayerByUid(data.OwnerUid) is IServerPlayer { ConnectionState: EnumClientState.Playing } owner) Show(owner, owner.Translate(key, words));
        else store.AddMissed(data.OwnerUid, key, words);
    }

    /// <summary>In the chat, so it can be read again, and in the middle of the screen.</summary>
    private void Show(IServerPlayer player, string text)
    {
        player.SendMessage(GlobalConstants.GeneralChatGroup, text, EnumChatType.Notification);
        api.SendIngameDiscovery(player, "companion-notice", text);
    }

    private void TellMissed(IServerPlayer player)
    {
        foreach (var notice in store.TakeMissed(player.PlayerUID))
        {
            player.SendMessage(GlobalConstants.GeneralChatGroup, player.Translate(notice.Key, notice.Words.ToArray<object>()), EnumChatType.Notification);
        }
    }

    private static void Refuse(IServerPlayer player, string key, params object[] args) => player.SendIngameError(key, player.Translate(key, args));

    /// <summary>Makes the trails around the admin visible for a moment, red ones are of hurt animals.</summary>
    private Answer ShowTrails(IServerPlayer? asking, string language)
    {
        if (asking == null) return (false, PlayerText.In(language, "debug-needs-player"));
        var here = asking.Entity.Pos.XYZ;
        var trails = Trails.All.Where(trail => trail.Points.Exists(point => point.Place.DistanceTo(here) < HearingDistance)).ToList();
        foreach (var trail in trails)
        {
            int color = trail.IsHurt ? ColorUtil.ToRgba(255, 200, 30, 30) : ColorUtil.ToRgba(255, 255, 190, 60);
            foreach (var point in trail.Points) api.World.SpawnParticles(new SimpleParticleProperties(6, 0, color, point.Place.AddCopy(-0.1, 0.1, -0.1), new Vec3d(0.2, 0.5, 0.2), new Vec3f(), new Vec3f(), 12, 0, 0.3f, 0.3f, EnumParticleModel.Cube) { VertexFlags = 200 });
        }
        return (true, PlayerText.In(language, "debug-companion-trails-done", trails.Count, string.Join(", ", trails.Select(trail => Lang.GetMatchingL(language, trail.NameKey)).Distinct())));
    }

    private const int PenHighlight = 7301, PenHighlightMs = 20000;

    /// <summary>Colours the ground of the pen around the nearest sleeping place, so that a gap in the fence is easy to find.</summary>
    private Answer ShowPen(IServerPlayer? asking, string language)
    {
        if (asking == null) return (false, PlayerText.In(language, "debug-needs-player"));
        BlockPos here = asking.Entity.Pos.AsBlockPos, bed = here.Copy();
        double best = double.MaxValue;
        api.World.BlockAccessor.WalkBlocks(here.AddCopy(-16, -6, -16), here.AddCopy(16, 6, 16), (block, x, y, z) =>
        {
            if (block is not BlockCompanionBed || here.DistanceSqTo(x, y, z) >= best) return;
            best = here.DistanceSqTo(x, y, z);
            bed = new BlockPos(x, y, z, here.dimension);
        });
        if (best == double.MaxValue) return (false, PlayerText.In(language, "debug-companion-pen-nobed"));
        var pen = Pens.Of(api).At(bed);
        if (!pen.IsEnclosed) return (false, PlayerText.In(language, "debug-companion-pen-none"));
        var ground = pen.Places.Select(place => place.AddCopy(0, -0.1, 0).AsBlockPos).Distinct().ToList();
        api.World.HighlightBlocks(asking, PenHighlight, ground, ground.Select(_ => ColorUtil.ToRgba(90, 60, 200, 90)).ToList());
        api.Event.RegisterCallback(_ => api.World.HighlightBlocks(asking, PenHighlight, []), PenHighlightMs);
        return (true, PlayerText.In(language, pen.IsComplete ? "debug-companion-pen-done" : "debug-companion-pen-incomplete", pen.Places.Count, pen.Room));
    }

    /// <summary>Hearts first, then the sparkles of a new level, around the nearest wolf or raccoon.</summary>
    private Answer ShowSampleEffects(IServerPlayer? asking, string language)
    {
        if (asking == null) return (false, PlayerText.In(language, "debug-needs-player"));
        var animal = api.World.GetNearestEntity(asking.Entity.Pos.XYZ, 16, 8, entity => entity.Alive && entity.HasBehavior<CompanionBehavior>())?.GetBehavior<CompanionBehavior>();
        if (animal == null) return (false, PlayerText.In(language, "debug-companion-effects-none"));
        animal.ShowAround(CompanionBehavior.HeartPacket);
        api.Event.RegisterCallback(_ => animal.ShowAround(CompanionBehavior.LevelPacket), 2500);
        return (true, PlayerText.In(language, "debug-companion-effects-done"));
    }

    /// <summary>For /op-trks debug, nothing of it is saved.</summary>
    private Answer ShowSampleNotices(IServerPlayer? asking, string language)
    {
        var receivers = DebugCommand.Receivers(api, asking);
        if (receivers.Count == 0) return (false, PlayerText.In(language, "debug-nobody"));
        foreach (var player in receivers)
        {
            string wolf = Lang.GetL(player.LanguageCode, "game:item-creature-wolf-eurasian-adult-male");
            void Sample(string name, params object[] words) => Show(player, DebugCommand.Mark + player.Translate("companion-notice-" + name, ["Alva", .. words]));
            Sample("tamed");
            Sample("threat", wolf);
            Sample("hurt", Config.RecoveryHours);
            Sample("recovered");
            Sample("perk", player.Translate("companion-perk-guardiansvigil"), player.Translate("companion-perk-guardiansvigil-hint"));
            Sample("level", player.Translate("companion-trait-trust"), player.Translate("companion-level-3"));
            Sample("behind");
            Sample("outside");
            Sample("bored");
            string ore = Lang.GetMatchingL(player.LanguageCode, "game:block-ore-medium-nativecopper-granite");
            Show(player, DebugCommand.Mark + player.Translate("companion-find", "Alva", ore, 12, player.Translate("companion-direction-ne")));
        }
        return (true, PlayerText.In(language, "debug-companion-notices-done"));
    }
}
