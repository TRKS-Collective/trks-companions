using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace TrksCompanions;

/// <summary>
/// Turns an animal of the game into one that can be tamed. The game attaches it to every animal that is listed in
/// assets/trkscompanions/patches/companions.json. On the client it only shows texts, everything else happens on the server.
/// </summary>
public class CompanionBehavior : EntityBehavior
{
    public const string Code = "trkscompanion";
    public const double MaxClaimDistance = 48;

    private const float NeedsEverySeconds = 5;

    /// <summary>The energy a full day costs, as with the tiredness of players: 0.75 of 12 per hour.</summary>
    private const double EnergyPerHour = 6.25;

    /// <summary>With full trust, stability sinks 60 % slower.</summary>
    private const double TrustCalms = 0.6;

    /// <summary>Under this quality food brings no bonus, at 100 the full one.</summary>
    private const float GoodNutrition = 50;

    /// <summary>A full meal of better food is forgotten after about a week in the game.</summary>
    private const double NutritionPerDay = 10;

    /// <summary>It leaves dung after it ate this much, in points of the food bar.</summary>
    private const float DungAfter = 70;

    /// <summary>An order teaches something again after this time.</summary>
    private const double HoursBetweenLessons = 0.25;

    private const int OwnFindEveryMs = 10 * 60 * 1000;

    /// <summary>How much of the food bar a small animal fills.</summary>
    private const float PreyFills = 70;

    private const float WormFills = 8, GrassFills = 14;

    /// <summary>A wild animal forgets that much of its trust when a player hits it.</summary>
    private const float LostByHitting = 25;

    private EntityBehaviorHealth? health;
    private EntityBehaviorTaskAI? ai;
    private CompanionWalk? walk;
    private float secondsToLook, secondsToNeeds;
    private long arriveHomeMs;
    private float lastGameFood;
    private Vec3d? lastPlace;
    private long nextOwnFindMs;
    private bool grewUp;
    private long untiedMs = -1000, pettedMs = -10000;

    public CompanionBehavior(Entity entity) : base(entity)
    {
        Data = new CompanionData(entity);
    }

    public CompanionData Data { get; }

    /// <summary>What its temperament changes.</summary>
    public Character Character => Character.Of(Data.Temperament);

    public Species Species { get; private set; } = null!; // set in Initialize

    /// <summary>Only on the server.</summary>
    public CompanionModule? Module { get; private set; }

    public CompanionMind Mind { get; private set; } = null!; // only on the server

    public CompanionSenses Senses { get; private set; } = null!; // only on the server

    public CompanionWork Work { get; private set; } = null!; // only on the server

    public IServerPlayer? Owner => entity.World.PlayerByUid(Data.OwnerUid) as IServerPlayer;

    public override string PropertyName() => Code;

    /// <summary>What it wears and carries. On both sides.</summary>
    public CompanionGear Gear { get; private set; } = null!; // set in Initialize

    public CompanionLeash Leash { get; private set; } = null!; // only on the server

    public Boredom Boredom { get; private set; } = null!; // only on the server

    public Breeding Breeding { get; private set; } = null!; // only on the server

    private double Now => entity.World.Calendar.TotalHours;

    /// <summary>Its owner is not in the game, so nothing may happen to it. Only on the server.</summary>
    public bool IsProtected => Module is { IsOn: true, Config.OfflineProtection: true } && Data.IsTame && Owner is not { ConnectionState: EnumClientState.Playing };

    private bool IsServer => entity.World.Side == EnumAppSide.Server;

    // ---- Start and end ----

    public override void Initialize(EntityProperties properties, JsonObject attributes)
    {
        base.Initialize(properties, attributes);
        Species = new Species(entity.Api, attributes, properties.Attributes);
        Gear = new CompanionGear(entity, Species);
        if (!IsServer) entity.WatchedAttributes.RegisterModifiedListener(CompanionGear.TreeName, OnGearChanged);
    }

    public override void AfterInitialized(bool onFirstSpawn)
    {
        base.AfterInitialized(onFirstSpawn);
        if (Species.Mount == MountKind.Game && entity.GetBehavior<EntityBehaviorRideable>() is { } mount) mount.CanSit += MaySit;
        if (!IsServer || entity is not EntityAgent animal) return;
        Module = entity.Api.ModLoader.GetModSystem<TrksCompanionsModSystem>()?.Companions;
        if (Module == null) return;

        Mind = new CompanionMind(this, animal);
        Senses = new CompanionSenses(this, animal);
        Work = new CompanionWork(this, animal);
        Leash = new CompanionLeash(this, animal);
        Boredom = new Boredom(this, animal);
        nextOwnFindMs = entity.World.ElapsedMilliseconds + entity.World.Rand.Next(OwnFindEveryMs);
        health = entity.GetBehavior<EntityBehaviorHealth>();
        if (health != null) health.onDamaged += OnDamaged;

        ai = entity.GetBehavior<EntityBehaviorTaskAI>();
        if (ai != null)
        {
            walk = new CompanionWalk(this, animal);
            AddTask(walk);
            if (Species.Damage > 0)
            {
                AddTask(new CompanionChase(this, animal));
                AddTask(new CompanionBite(this, animal));
            }
            ai.TaskManager.OnShouldExecuteTask += Mind.Allows;
        }
        lastGameFood = GameFood;
        Breeding = new Breeding(this, animal);
        if (onFirstSpawn) Breeding.LookForMother();

        if (!Data.IsTame) return;
        if (Module.WasReleased(Data.Id))
        {
            Data.Clear();

            // The world around it has to be there first.
            entity.World.RegisterCallback(_ => { if (entity.Alive) Gear.DropAll(); }, 1000);
            return;
        }
        Data.RememberLevels(onlyMissing: true);
        GiveTemperament();
        CheckPerks(isQuiet: true);
        Module.Add(this);

        // It just grew up. The world has to know it first.
        if (Species.Becomes != null) entity.World.RegisterCallback(_ => { if (entity.Alive && Data.IsTame) Become(); }, 500);
    }

    private void AddTask(IAiTask task)
    {
        ai!.TaskManager.AddTask(task);
        task.AfterInitialize();
    }

    public override void OnEntityDespawn(EntityDespawnData despawn)
    {
        base.OnEntityDespawn(despawn);
        if (Module != null && Data.IsTame && !grewUp) Module.Remove(this, despawn?.Reason ?? EnumDespawnReason.Unload);
    }

    public override void OnEntityDeath(DamageSource source)
    {
        base.OnEntityDeath(source);
        if (Module != null) DropEverything();
        if (Module != null && Data.IsTame) Module.OnDeath(this);
    }

    /// <summary>The game replaces a pup with a new, adult animal. Everything goes along.</summary>
    public void GrowInto(Entity adult)
    {
        if (!Data.IsTame && Data.Taming <= 0 && !Data.WasBornWithPeople && !IsStray) return;
        Data.CopyTo(adult);
        Gear.CopyTo(adult);
        grewUp = true;
        if (Data.IsTame) Module?.OnGrownUp(this);
    }

    /// <summary>
    /// The game has its own tame horses, camels, elks and moose, which already know saddles, bridles and bags. So a wild one turns into
    /// one of those when it is tamed. It keeps its name, its owner and everything it learned.
    /// </summary>
    public void Become()
    {
        if (Module == null || Species.IsYoung || Species.Becomes is not { } code || entity.World.GetEntityType(code) is not { } type) return;
        var tamed = entity.World.ClassRegistry.CreateEntity(type);
        tamed.Pos.SetFrom(entity.Pos);
        tamed.WatchedAttributes = entity.WatchedAttributes.Clone();
        tamed.LogicalId = entity.LogicalId;

        // Nobody has to break in an animal that trusts its rider.
        tamed.WatchedAttributes.SetInt("remainingSaddleBreaksRequired", 0);
        tamed.WatchedAttributes.SetDouble("training", 1);
        Leash?.Untie();
        grewUp = true;
        Module.Forget(this);
        entity.Die(EnumDespawnReason.Expire);
        entity.World.SpawnEntity(tamed);
    }

    // ---- Riding ----

    public bool IsRidden => CompanionMount.IsRidden(entity);

    /// <summary>
    /// For the animals that the game lets players ride. Food, water and gear in the hand are meant for the animal and not for the saddle,
    /// and a tame one without a saddle gets petted. Nobody rides a companion of somebody else.
    /// </summary>
    private bool MaySit(EntityAgent byEntity, out string? errorMessage)
    {
        errorMessage = null;
        if (byEntity is not EntityPlayer { Player: { } player } person) return true;
        var hand = person.RightHandItemSlot;
        if (Species.Eats(hand?.Itemstack)) return false;
        if (!Data.IsTame) return true;
        if (Data.OwnerUid != player.PlayerUID) errorMessage = "trkscompanions-notyours";
        if (errorMessage != null || Data.IsBadlyHurt || Data.IsWaitingAsleep || Data.Carried != null || CompanionLeash.IsOn(entity)) return false;
        return hand is { Empty: true } && entity.GetBehavior<EntityBehaviorRideableAccessories>()?.Inventory?.Any(slot => slot.Itemstack?.ItemAttributes?["isSaddle"].AsBool() == true) == true;
    }

    /// <summary>It only listens to its rider now.</summary>
    public void OnMounted()
    {
        if (Module == null) return;
        Work.Stop();
        Mind.Forget();
        StopWalking();
    }

    /// <summary>Who waits or stands guard does it where the ride ended.</summary>
    public void OnUnmounted()
    {
        if (Module == null || !Data.IsTame || !entity.Alive) return;
        if (Data.Order is not (CompanionOrder.Follow or CompanionOrder.Home)) Data.Post = entity.Pos.AsBlockPos;
        Mind.OnOrder();
    }

    /// <summary>Some animals are faster than others of their kind. Works on both sides, because the program of the rider moves the animal.</summary>
    private void UpdateSpeed()
    {
        double wanted = Data.IsTame && Has(PerkId.Fleetfoot) ? Fleetness : 1;
        if (wanted == speed || entity.GetBehavior<EntityBehaviorGait>() is not { } behavior) return;
        foreach (var gait in behavior.Gaits.Values) gait.MoveSpeed *= (float)(wanted / speed);
        speed = wanted;
    }

    private const double Fleetness = 1.15;
    private double speed = 1;

    // ---- Every second ----

    public override void OnGameTick(float dt)
    {
        if (!entity.Alive || (Module == null && IsServer)) return;
        if ((secondsToLook -= dt) <= 0)
        {
            secondsToLook = 1;
            UpdateSpeed();
            if (Module == null) return;
            if (Data.IsTame) WaitForOwner();
            ShowPackRole();
            Mind.LookAround();
            StopForbiddenTasks();
            Leash.Check();
            Gear.CloseForFarPlayers();
            if (Data.IsTame || Data.Taming > 0 || Data.WasBornWithPeople || IsStray) KeepInWorld();
            if (arriveHomeMs > 0 && entity.World.ElapsedMilliseconds > arriveHomeMs) ArriveHome();
        }
        if (Module != null && (secondsToNeeds -= dt) <= 0)
        {
            secondsToNeeds = NeedsEverySeconds;
            if (!Data.IsTame || !Module.IsOn) return;
            Breeding.Watch();
            UpdateNeeds();
        }
    }

    /// <summary>A task that already runs does not ask again. This ends it when the animal calms down or gets an order.</summary>
    private void StopForbiddenTasks()
    {
        if (ai == null) return;
        foreach (var task in ai.TaskManager.ActiveTasksBySlot)
        {
            if (task != null && !Mind.Allows(task)) ai.TaskManager.StopTask(task.Slot);
        }
    }

    /// <summary>The game removes wild animals after a while.</summary>
    private void KeepInWorld()
    {
        entity.WatchedAttributes.SetDouble("despawnTotalDays", entity.World.Calendar.TotalDays + 1000);
        if (entity.GetBehavior<EntityBehaviorDespawn>() is { } despawn) despawn.DeathTime = 0;
    }

    /// <summary>Lets the time that passed since the last time count for everything.</summary>
    private void UpdateNeeds()
    {
        // The game does not run places without players, and players sleep through whole nights. The animal looked after itself in the meantime.
        double hours = Math.Max(0, Now - Data.NeedsAt), ownerHours = Module!.OwnerHours(Data.OwnerUid);

        // Only the time counts in which its owner was in the game and not away with /afk, also if the animal was not in memory.
        if (Module.Config.OfflineProtection && Data.NeedsOwnerHours >= 0) hours = Math.Clamp(ownerHours - Data.NeedsOwnerHours, 0, hours);
        Data.NeedsOwnerHours = ownerHours;
        bool wasAlone = hours > 1;
        float foodBefore = Data[Trait.Food], waterBefore = Data[Trait.Water], energyBefore = Data[Trait.Energy];
        Data.NeedsAt = Now;

        if (Data.IsBadlyHurt)
        {
            if (Now >= Data.HurtUntil) Recover();
            else if (!entity.AnimManager.IsAnimationActive(Species.SleepAnimation)) LieDown();
            return;
        }
        if (IsProtected)
        {
            lastGameFood = GameFood;
            return;
        }

        UpdateNutrition(hours);
        float needs = (float)(hours * Module!.Config.NeedsSpeed);
        float found = Math.Max(0, GameFood - lastGameFood) * Species.Portion; // It gets less when it has young ones, that is no hunger.
        Data.Digesting += found;
        Data[Trait.Food] += found - (float)(needs * 100 / Species.FoodHours);
        lastGameFood = GameFood;
        Data[Trait.Water] -= (float)(needs * 100 / Species.WaterHours);

        bool isAsleep = walk?.IsAsleep == true;
        var rest = IsInBed ? RestInBed : Rest.OnGround;
        if (isAsleep) Data[Trait.Energy] += (float)(hours * rest.Energy);
        else Data[Trait.Energy] -= (float)(needs * EnergyPerHour * (Work.IsActive || IsRidden ? 1.5 : Data.Order == CompanionOrder.Stay ? 0.5 : 1) * Stamina * Character.Tires);

        if (wasAlone)
        {
            // Hungry and rested, but never starved.
            Data[Trait.Food] = Math.Max(Data[Trait.Food], Math.Min(foodBefore, 25));
            Data[Trait.Water] = Math.Max(Data[Trait.Water], Math.Min(waterBefore, 25));
            Data[Trait.Energy] = Math.Max(energyBefore, 80);
        }
        UpdateStability(Math.Min(hours, 1));

        double together = Math.Min(hours, 1); // Nobody was with it before.
        bool isWell = Data[Trait.Food] > 20 && Data[Trait.Water] > 20;
        bool isMiserable = Data[Trait.Food] < 2 || Data[Trait.Water] < 2;
        if (isMiserable) Data[Trait.Trust] -= (float)together;
        else if (isWell && Owner?.Entity is { } owner && owner.Pos.DistanceTo(entity.Pos) < 20) Learn(Trait.Trust, 0.4 * together);
        if (Mates(15).Any()) Learn(Trait.Social, 0.6 * together);
        if (Data.Order == CompanionOrder.Guard) Learn(Trait.Instinct, 0.4 * together);

        // Running keeps it fit. The distance counts since the last time, which is some seconds.
        double distance = lastPlace?.DistanceTo(entity.Pos.XYZ) ?? 0;
        lastPlace = entity.Pos.XYZ;
        if (IsRidden && distance > 6) Learn(Trait.Trust, 0.4 * together);
        if (!wasAlone && !isAsleep) Boredom.Update(needs, isOnTheMove: !IsJumping && distance > 6);
        if (!wasAlone && !IsJumping && distance is > 6 and < 60)
        {
            Learn(Trait.Endurance, 1.5 * together);
            Learn(Trait.Agility, together);
        }
        if (!isAsleep && Data.Digesting >= DungAfter && Module.Config.Dung) LeaveDung();
        if (!isAsleep && !wasAlone) LookAroundAlone();

        if (health != null && isWell && health.Health < health.MaxHealth) health.Health = Math.Min(health.MaxHealth, health.Health + (float)(hours * health.MaxHealth * (isAsleep ? rest.Health : 0.04)));
        if (Module.Config.DieOfOldAge && AgeInYears > Species.MaxYears) Module.OnOldAge(this);
    }

    /// <summary>The same value that players feel at this place. Below 1 the place is unstable. An animal that trusts its owner stays calm longer.</summary>
    private void UpdateStability(double hours)
    {
        if (!entity.World.Config.GetBool("temporalStability", true))
        {
            Data[Trait.Stability] = 100;
            return;
        }
        float here = entity.Api.ModLoader.GetModSystem<SystemTemporalStability>()!.GetTemporalStability(entity.Pos.X, entity.Pos.Y, entity.Pos.Z);
        double calm = (1 - Data[Trait.Trust] / 100 * TrustCalms) * (1 - 0.25 * Nourished);
        Data[Trait.Stability] += (float)(hours * (here < 1 ? (here - 1) * 40 * calm : 20));
    }

    // ---- Good food ----

    /// <summary>From 0 to 1. Good food makes it healthier, calmer, more trusting, faster and tougher.</summary>
    public float Nourished => Math.Clamp((Data[Trait.Nutrition] - GoodNutrition) / (100 - GoodNutrition), 0, 1);

    /// <summary>Everything that a tame animal eats goes through here.</summary>
    public void Eat(ItemStack food)
    {
        float portion = Species.PortionOf(food), quality = Species.QualityOf(food);
        string meal = food.Collectible.Code.ToString();
        if (meal != Data.LastMeal && Data.LastMeal != "") quality = Math.Min(100, quality + 8);
        Data.LastMeal = meal;
        Data[Trait.Nutrition] += (quality - Data[Trait.Nutrition]) * Math.Min(1, portion / 100);
        Data[Trait.Food] += portion;
        Data.Digesting += portion;
        UpdateNutrition(0);
        Breeding.OnMeal();
        lastGameFood = GameFood;
    }

    private void UpdateNutrition(double hours)
    {
        Data[Trait.Nutrition] -= (float)(hours / entity.World.Calendar.HoursPerDay * NutritionPerDay * Module!.Config.NeedsSpeed);
        health?.SetMaxHealthModifiers(Code, (float)Math.Round(health.BaseMaxHealth * 0.25f * Nourished, 1));
    }

    private void LeaveDung()
    {
        // If the place does not fit, it tries again a little later, but never saves up more than one.
        if (Module!.PlaceDung(this)) Data.Digesting = 0;
        else Data.Digesting = DungAfter;
    }

    /// <summary>Now and then it notices something without being asked.</summary>
    private void LookAroundAlone()
    {
        if (!Module!.Config.FindAlone || entity.World.ElapsedMilliseconds < nextOwnFindMs || Work.IsActive || Mind.Target != null || Data.Order == CompanionOrder.Guard) return;
        if (Species.IsYoung || Owner?.Entity is not { Alive: true } owner || owner.Pos.DistanceTo(entity.Pos) > 20) return;
        nextOwnFindMs = entity.World.ElapsedMilliseconds + (long)((OwnFindEveryMs / 2 + entity.World.Rand.Next(OwnFindEveryMs)) / Character.FindsAlone);
        if (Senses.Nearest(Data.LooksFor, Senses.Radius / 2) is not { } find) return;
        Senses.Remember(find);
        Learn(Trait.Sense, 0.5);
        Module.ReportFind(this, find, isQuiet: true);
    }

    public void DropEverything()
    {
        DropCarried();
        Gear.DropAll();
    }

    public void DropCarried()
    {
        if (Data.Carried is not { } carried) return;
        Data.Carried = null;
        entity.World.SpawnItemEntity(carried, entity.Pos.XYZ.Add(0, 0.3, 0));
    }

    // ---- Learning and what it brings ----

    /// <summary>With more trust it learns faster, and everything it can already makes the next step harder. A confused animal learns nothing.</summary>
    public void Learn(Trait trait, double points)
    {
        if (Data[Trait.Stability] < 25) return;
        double ease = 1 / (1 + Data[trait] / 25);
        Data[trait] += (float)(points * ease * (0.5 + Data[Trait.Trust] / 100) * (trait == Trait.Trust ? 1 + 0.3 * Nourished : 1) * CharacterHelps(trait) * Module!.Config.LearningSpeed);
        CheckPerks(isQuiet: false);

        int level = CompanionData.LevelOf(Data[trait]);
        if (level <= (Data.BestLevel(trait) ?? 0)) return;
        Data.SetBestLevel(trait, level);
        Module.OnLevel(this, trait, level);
    }

    private double CharacterHelps(Trait trait)
    {
        bool isAlone = !(Owner?.Entity?.Pos.DistanceTo(entity.Pos) < 20) && !Mates(20).Any();
        return Character.LearningSpeed(trait) * (isAlone ? Character.LearnsAlone : 1);
    }

    // ---- Perks and temperament ----

    /// <summary>Whether it has this perk by nature or has learned it. Pups have none yet.</summary>
    public bool Has(PerkId id) => !Species.IsYoung && Array.Find(Species.Perks, perk => perk.Id == id) is { } perk && (perk.Trait == null || (Data.Perks & perk.Bit) != 0);

    /// <summary>Learns the perks it is good enough for now.</summary>
    /// <param name="isQuiet">For what it can already when it comes into the world or is tamed.</param>
    public void CheckPerks(bool isQuiet)
    {
        if (Species.IsYoung) return;
        foreach (var perk in Species.Perks)
        {
            if (perk.Trait is not { } trait || (Data.Perks & perk.Bit) != 0 || Data[trait] < perk.Needed) continue;
            Data.Perks |= perk.Bit;
            if (!isQuiet) Module!.OnPerk(this, perk);
        }
    }

    /// <summary>Animals from before there were temperaments get one too.</summary>
    public void GiveTemperament()
    {
        if (Data.Temperament == Temperament.Unknown) Data.Temperament = Species.RollTemperament(entity.World.Rand);
    }

    /// <summary>How much a meal counts while it is being tamed.</summary>
    /// <param name="isCrouching">Whoever makes themselves small scares it less.</param>
    public double TamingEase(bool isCrouching)
    {
        // Animals bred by players know people, up to ten generations count.
        int generations = Math.Clamp(entity.WatchedAttributes.GetInt("generation"), 0, 10);
        return Character.Taming * (1 + generations * 0.1) * (isCrouching ? 1.2 : 1) * (Data.WasBornWithPeople || IsStray ? 1.5 : 1);
    }

    /// <summary>How fast it gets tired: up to 40 % slower with endurance, up to 25 % slower with good food.</summary>
    private double Stamina => (1 - Data[Trait.Endurance] * 0.004) * (1 - 0.25 * Nourished);

    /// <summary>How often a bite or hit misses it, at most every fourth time.</summary>
    public double DodgeChance => Data[Trait.Energy] < 15 ? 0 : Data[Trait.Agility] * 0.002 + 0.05 * Nourished + Character.Dodges;

    /// <summary>From 8 to 24 blocks.</summary>
    public double GuardRadius => 8 + Data[Trait.Instinct] * 0.16;

    /// <summary>Up to 50 % more with strength and 15 % more next to a companion it likes, 25 % if they fight as a pack. Tired animals bite weaker.</summary>
    public float BiteDamage
        => Species.Damage * (1 + Data[Trait.Strength] / 200) * (Data[Trait.Social] >= 50 && Mates(12).Any() ? Has(PerkId.PackCoordination) ? 1.25f : 1.15f : 1) * Character.Damage * (Data[Trait.Energy] < 15 ? 0.7f : 1);

    public float HealthShare => health is { MaxHealth: > 0 } ? health.Health / health.MaxHealth : 1;

    public double AgeInYears => Math.Max(0, (Now - Data.BornAt) / entity.World.Calendar.HoursPerDay / entity.World.Calendar.DaysPerYear);

    /// <summary>Whether it does what it hears.</summary>
    public bool Obeys()
    {
        double refuses = (100 - Data[Trait.Obedience]) * 0.003 + Character.Refuses;
        if (Data[Trait.Stability] < 25) refuses += 0.3;
        if (Data[Trait.Energy] < 10) refuses += 0.2;
        if (Boredom.IsBored) refuses += Boredom.Refuses;
        if (Gear.Collar != null) refuses -= 0.05;
        bool obeys = entity.World.Rand.NextDouble() >= refuses;

        // Clicking the same order again and again teaches nothing.
        if (Now - Data.LastOrder >= HoursBetweenLessons)
        {
            Data.LastOrder = Now;
            Learn(Trait.Obedience, (obeys ? 1.6 : 0.6) * (Gear.Collar != null ? 1.25 : 1));
        }
        return obeys;
    }

    /// <summary>The other companions of the same owner nearby.</summary>
    public IEnumerable<CompanionBehavior> Mates(double radius)
        => Module!.Of(Data.OwnerUid).Where(other => other != this && !other.Data.IsBadlyHurt && other.entity.Pos.DistanceTo(entity.Pos) <= radius);

    /// <summary>The pack it lives in, if there are enough companions near it.</summary>
    public Pack? Pack => Module?.Packs.Of(this);

    /// <summary>For the players: 1 leads the pack, 2 is on watch, 0 nothing of both.</summary>
    private const string PackRoleAttribute = "trksPackRole";

    private void ShowPackRole()
    {
        var pack = Pack;
        int role = pack == null ? 0 : pack.Leader == this ? 1 : pack.Guard == this ? 2 : 0;
        if (entity.WatchedAttributes.GetInt(PackRoleAttribute) != role) entity.WatchedAttributes.SetInt(PackRoleAttribute, role);
    }

    public void Visit(CompanionBehavior mate)
    {
        Boredom.Enjoys(5);
        mate.Boredom.Enjoys(5);
        Learn(Trait.Social, 0.5);
        mate.Learn(Trait.Social, 0.5);
    }

    /// <summary>Gaits that animals of the game have for a single leap or an attack.</summary>
    private static readonly string[] TricksOnly = ["jump", "stot", "charge", "stalk"];

    /// <summary>The fastest or a comfortable way to walk on land that its model has. Tired animals do not run.</summary>
    public GaitMeta? GaitFor(bool fast)
    {
        var gaits = entity.GetBehavior<EntityBehaviorGait>()?.Gaits.Values.Where(gait => gait.Environment == EnumHabitat.Land && gait.HasForwardMotion && gait.Natural && !TricksOnly.Contains(gait.Code)).OrderBy(gait => gait.MoveSpeed).ToList();
        if (gaits is not { Count: > 0 }) return null;
        return !fast ? gaits[0] : Data.IsTame && Data[Trait.Energy] < 15 ? gaits[gaits.Count / 2] : gaits[^1];
    }

    // ---- Orders ----

    /// <param name="post">Where it should wait. Null for where it is.</param>
    public void Obey(CompanionOrder order, BlockPos? post)
    {
        Data.Order = order;
        Data.Post = post ?? entity.Pos.AsBlockPos;
        guardedClaim = null;
        arriveHomeMs = 0;
        Work.Stop();
        Mind.Forget();
        Mind.ForgetNoWay();
        Mind.OnOrder();
        Boredom.OnOrder();
        Mind.IsOnTheWay = post != null || order == CompanionOrder.Home;
        ai?.TaskManager.StopTask<CompanionWalk>();
        ai?.TaskManager.StopTask<CompanionChase>();
    }

    public void StopWalking() => ai?.TaskManager.StopTask<CompanionWalk>();

    private LandClaim? guardedClaim;

    /// <summary>If a guard stands on a claim, it watches over all of it.</summary>
    public LandClaim? GuardedClaim
        => Data.Order == CompanionOrder.Guard && Data.Post is { } post ? guardedClaim ??= entity.World.Claims.Get(post)?.FirstOrDefault() : null;

    private bool IsInBed => BedPlace is { } bed && bed.DistanceTo(entity.Pos.XYZ) < 2;

    private Rest RestInBed => Rest.Of(entity.World.BlockAccessor.GetBlock(Data.Bed!));

    /// <summary>The pen around its sleeping place, if it is inside. Null if there is none or if something is missing there.</summary>
    public Pen? PenAround => Data.Bed is { } bed && BedPlace is { } place && place.DistanceTo(entity.Pos.XYZ) < 40 && Pens.Of(entity.Api).At(bed) is { IsComplete: true } pen && pen.Contains(entity.Pos.XYZ) ? pen : null;

    /// <summary>Where it sleeps. Null if it has no sleeping place or if that is gone.</summary>
    public Vec3d? BedPlace
    {
        get
        {
            if (Data.Bed is not { } bed) return null;

            // An area that is not loaded has no blocks, but the place is probably still there.
            bool isLoaded = entity.World.BlockAccessor.GetChunkAtBlockPos(bed) != null;
            return isLoaded && entity.World.BlockAccessor.GetBlock(bed) is not BlockCompanionBed ? null : new Vec3d(bed.X + 0.5, bed.InternalY + 0.2, bed.Z + 0.5);
        }
    }

    public void ArriveHomeSoon()
    {
        if (arriveHomeMs == 0) arriveHomeMs = entity.World.ElapsedMilliseconds + 12000;
    }

    private void ArriveHome()
    {
        arriveHomeMs = 0;
        if (Data.Order == CompanionOrder.Home && BedPlace is { } bed) JumpTo(bed);
    }

    /// <summary>Its owner was just teleported and it follows in a moment. Until then it is far away, but not left behind.</summary>
    public bool IsTravelling { get; set; }

    /// <summary>Right before its owner puts it into the pet backpack. The game only knows that it was picked up.</summary>
    public bool IsGettingIntoPack { get; set; }

    public bool IsJumping => entity.Teleporting || IsTravelling;

    /// <summary>The owner lets it go. It stays calm for a day, then it is a wild animal like any other.</summary>
    public void SetFree()
    {
        Leash.Untie();
        DropEverything();
        Work.Stop();
        Data.Clear();
        Data.CalmUntil = Now + 24;
        entity.WatchedAttributes.SetDouble("despawnTotalDays", entity.World.Calendar.TotalDays + 1);
    }

    public void JumpTo(Vec3d place)
    {
        if (entity.Teleporting) return;
        ai?.TaskManager.StopTask<CompanionWalk>();
        entity.TeleportToDouble(place.X, place.Y, place.Z);
    }

    /// <summary>Bees hurt a little through the thick fur, but never badly.</summary>
    public void GetStung()
    {
        entity.World.PlaySoundAt(new AssetLocation("game:sounds/creature/beesting"), entity, null, true, 16);
        if (health != null && HealthShare > 0.5) health.Health -= 1;
    }

    // ---- Food and water ----

    /// <summary>A wild animal that just ate leaves players alone. Young ones without parents and animals that grew up with players do it anyway.</summary>
    public bool IsCalm => IsSated || Data.WasBornWithPeople || IsStray;

    /// <summary>It just ate and does not look for more.</summary>
    public bool IsSated => Now < Data.CalmUntil;

    public bool IsStray => Now < Data.StrayUntil;

    /// <summary>Not wild: a player bred it.</summary>
    public bool IsUsedToPeople => Data.WasBornWithPeople || entity.WatchedAttributes.GetInt("generation") > 0;

    /// <summary>The game counts meals from troughs and bushes here.</summary>
    private float GameFood => entity.WatchedAttributes.GetTreeAttribute("hunger")?.GetFloat("saturation") ?? 0;

    public void EatFromGround(EntityItem food)
    {
        if (!food.Alive || food.Itemstack is not { StackSize: > 0 } stack) return;
        var eaten = stack.Clone();
        stack.StackSize--;
        if (stack.StackSize <= 0) food.Die(EnumDespawnReason.PickedUp);
        else food.WatchedAttributes.MarkPathDirty("itemstack");
        PlayEat(eaten);
        if (Data.IsTame) Eat(eaten);
        else Data.CalmUntil = Now + Math.Max(3, Species.HoursBetweenMeals);
    }

    /// <summary>It found something to eat in nature, so it fills less than a meal from its owner.</summary>
    public void EatFind(ItemStack food)
    {
        Data[Trait.Food] += WormFills * food.StackSize;
        Data.Digesting += WormFills * food.StackSize;
        PlayEat(food);
    }

    public void EatFrom(BlockEntityBowl bowl)
    {
        ItemStack? eaten = null;
        while (Data[Trait.Food] < 85 && bowl.FoodFor(Species) is { } stack)
        {
            eaten = stack.Clone();
            Eat(stack);
            bowl.TakeFood(stack);
        }
        PlayEat(eaten);
    }

    /// <summary>Plant eaters find this everywhere. Like mown grass it grows back.</summary>
    public void Graze(BlockPos grass)
    {
        var block = entity.World.BlockAccessor.GetBlock(grass);
        if (!CompanionSenses.IsGrass(block) || entity.World.GetBlock(block.CodeWithVariant("tallgrass", "eaten")) is not { } eaten) return;
        var crumbs = new ItemStack(block);
        entity.World.BlockAccessor.SetBlock(eaten.Id, grass);
        Data[Trait.Food] += GrassFills;
        Data.Digesting += GrassFills;
        PlayEat(crumbs);
    }

    /// <summary>It ate what it hunted for itself. Nothing of it is left for players then.</summary>
    public void EatPrey(Entity prey)
    {
        Data[Trait.Food] += PreyFills;
        Data.Digesting += PreyFills;

        // A pack shares what it killed.
        foreach (var mate in Pack?.Members.Where(mate => mate != this && mate.Species.Family == Species.Family && mate.entity.Pos.DistanceTo(entity.Pos) < 12).ToList() ?? [])
        {
            mate.Data[Trait.Food] += PreyFills / 2;
            mate.Data.Digesting += PreyFills / 2;
        }
        if (prey.GetBehavior<EntityBehaviorDeadDecay>() is { } decay) decay.DecayNow();
        else prey.Die(EnumDespawnReason.Removed);
    }

    /// <summary>One piece of food that was not meant for it.</summary>
    public void Steal(ItemSlot slot, BlockEntity holder)
    {
        if (slot.Empty || !Species.Eats(slot.Itemstack)) return; // Somebody else was faster.
        var stolen = slot.TakeOut(1)!;
        slot.MarkDirty();
        if (holder is BlockEntityGroundStorage { TotalStackSize: 0 })
        {
            entity.World.BlockAccessor.SetBlock(0, holder.Pos);
            entity.World.BlockAccessor.TriggerNeighbourBlockUpdate(holder.Pos);
        }
        else holder.MarkDirty(true);
        Data.LastTheft = Now;
        Eat(stolen);
        PlayEat(stolen);
        Module!.Report(this, "companion-stole", language => [Vintagestory.API.Config.Lang.GetMatchingL(language, Find.NameKeyOf(stolen.Collectible))]);
    }

    /// <summary>Out of a bucket that stands on the ground.</summary>
    public void DrinkFromBucket(BlockPos place)
    {
        if (entity.World.BlockAccessor.GetBlock(place) is not BlockLiquidContainerBase bucket) return;
        int portion = (int)(DrinkingWater.LitresPerPortion * (BlockLiquidContainerBase.GetContainableProps(bucket.GetContent(place))?.ItemsPerLitre ?? 100));
        while (Data[Trait.Water] < 85 && bucket.TryTakeContent(place, portion) is { StackSize: > 0 }) Data[Trait.Water] += DrinkingWater.PointsPerPortion;
    }

    /// <param name="bowl">Null for open water.</param>
    public void Drink(BlockEntityBowl? bowl)
    {
        if (bowl == null) Data[Trait.Water] = 100;
        while (Data[Trait.Water] < 85 && bowl?.TakeWater() == true) Data[Trait.Water] += DrinkingWater.PointsPerPortion;
    }

    public BlockEntityBowl? NearestBowl(double radius, System.Func<BlockEntityBowl, bool> matches)
        => entity.Api.ModLoader.GetModSystem<POIRegistry>()!.GetNearestPoi(entity.Pos.XYZ, (float)radius, poi => poi is BlockEntityBowl bowl && matches(bowl)) as BlockEntityBowl;

    /// <param name="food">Crumbs of it fly around. Null for none.</param>
    public void PlayEat(ItemStack? food = null)
    {
        entity.World.PlaySoundAt(new AssetLocation("sounds/creature/animal-eat1"), entity, null, true, 16);
        if (food == null) return;
        var mouth = entity.Pos.AheadCopy(entity.SelectionBox.XSize * 0.6).XYZ.Add(0, entity.SelectionBox.Y2 * 0.25, 0);
        entity.World.SpawnCubeParticles(mouth, food, 0.15f, 8, 0.5f);
    }

    // ---- Fights ----

    private float OnDamaged(float damage, DamageSource source)
    {
        if (source.Type == EnumDamageType.Heal || Module == null) return damage;
        if (!Data.IsTame)
        {
            if (source.GetCauseEntity() is not EntityPlayer) return damage;
            // Whoever hits it loses its patience, and some of its trust.
            Data.CalmUntil = Data.StrayUntil = 0;
            Data.WasBornWithPeople = false;
            if (Data.Taming > 0) Data.Taming = Math.Max(0, Data.Taming - LostByHitting);
            return damage;
        }

        // Drowning in mercy is no fun: while it recovers, nothing can hurt it.
        if (Data.IsBadlyHurt || !Module.IsOn || IsProtected || Data.IsWaitingAsleep) return 0;
        var attacker = source.GetCauseEntity();
        if (attacker is EntityPlayer player && (player.PlayerUID == Data.OwnerUid || !Module.Config.PlayersCanHurt)) return 0;
        if (attacker?.GetBehavior<CompanionBehavior>()?.Data is { IsTame: true } other && (other.OwnerUid == Data.OwnerUid || !Module.Config.PlayersCanHurt)) return 0;

        Mind.HurtBy(attacker);
        if (attacker != null && entity.World.Rand.NextDouble() < DodgeChance) return 0;
        damage *= (1 - Data[Trait.Instinct] * 0.003f) * (Has(PerkId.ThickHide) ? 0.8f : 1);
        if (Has(PerkId.ProtectiveBond) && Mind.ProtectsOwner) damage *= 0.8f;
        if (Module.Config.CanDie || health == null || health.Health > damage) return damage;
        BecomeBadlyHurt();
        return 0;
    }

    private long ambushedId;

    /// <summary>With the perk Ambush the first bite at its prey is the strongest.</summary>
    public float BiteDamageAt(Entity victim)
    {
        bool isSurprise = Has(PerkId.Ambush) && Mind.IsHunting && ambushedId != victim.EntityId;
        ambushedId = victim.EntityId;
        return BiteDamage * (isSurprise ? 2 : 1);
    }

    public void OnBite(Entity victim)
    {
        Learn(Trait.Strength, 0.25);
        Learn(Trait.Agility, 0.25);
        if (victim.Alive) return;
        Learn(Trait.Strength, 1.5);
        Boredom.Enjoys(25);
        if (Work.Prey == victim) Work.OnKill(victim);
        else if (Mates(40).FirstOrDefault(mate => mate.Work.Prey == victim) is { } hunter) hunter.Work.OnKill(victim); // It only helped.
        else if (Mind.IsHunting) Mind.GoEat(victim);
        else Learn(Trait.Instinct, 1.5);
        Mind.Forget();
    }

    /// <summary>How long it is out of action when it gets badly hurt: shortest in a good sleeping place, longest without any.</summary>
    public double RecoveryHours => Module!.Config.RecoveryHours * (BedPlace != null ? RestInBed : Rest.OnGround).Recovery;

    private void BecomeBadlyHurt()
    {
        health!.Health = 1;
        Data.HurtUntil = Now + Math.Max(0.1, RecoveryHours);
        Data[Trait.Trust] -= 5;
        Work.Stop();
        Mind.Forget();
        ai?.TaskManager.StopTasks();
        LieDown();
        Module!.OnBadlyHurt(this);

        // Its owner carries it home, so to speak. Without a sleeping place it lies where it is.
        entity.World.RegisterCallback(_ =>
        {
            if (!entity.Alive || !Data.IsBadlyHurt || BedPlace is not { } bed) return;
            Leash.Untie();
            JumpTo(bed);
        }, 4000);
    }

    // ---- While its owner is not in the game ----

    /// <summary>Farther away than this it sleeps where it is, or nobody would find it again on a journey.</summary>
    private const float FarthestBed = 100;

    /// <summary>A short break in the connection is no reason to go to bed, and its old place may take a moment to load.</summary>
    private const int SecondsBeforeSleep = 3, SecondsToReturn = 20;

    private int secondsWithoutOwner, secondsSinceReturn;

    /// <summary>Once per second. It works the same after a restart, because all it needs is saved with the animal.</summary>
    private void WaitForOwner()
    {
        if (!IsProtected)
        {
            secondsWithoutOwner = 0;
            if (Data.IsWaitingAsleep) WakeUp();
            return;
        }
        secondsSinceReturn = 0;
        if (Data.IsBadlyHurt) return; // It lies at its sleeping place already.
        if (Data.IsWaitingAsleep)
        {
            if (!entity.AnimManager.IsAnimationActive(Species.SleepAnimation)) LieDown();
            return;
        }

        // While its owner is joining, it is safe but stays awake.
        if (Owner is { ConnectionState: EnumClientState.Connecting or EnumClientState.Connected } || ++secondsWithoutOwner < SecondsBeforeSleep) return;
        Work.Stop();
        Mind.Forget();
        ai?.TaskManager.StopTasks();
        Data.IsWaitingAsleep = true;
        Data.LeftAt = null;
        LieDown();

        // On a leash it stays where it was tied.
        if (Data.Bed is not { } bed || Leash.Middle != null || bed.dimension != entity.Pos.Dimension || entity.World.BlockAccessor.GetChunkAtBlockPos(bed) == null) return;
        if (BedPlace is not { } place || place.DistanceTo(entity.Pos.XYZ) is < 1 or > FarthestBed) return;
        Data.LeftAt = entity.Pos.AsBlockPos;
        JumpTo(place);
    }

    /// <summary>It goes back to where it was and on with its order.</summary>
    private void WakeUp()
    {
        if (entity.Teleporting) return;
        if (Data.LeftAt is { } place && Data.Order != CompanionOrder.Home && !Data.IsBadlyHurt)
        {
            bool isLoaded = entity.World.BlockAccessor.GetChunkAtBlockPos(place) != null;
            if (!isLoaded && ++secondsSinceReturn < SecondsToReturn) return;
            if (isLoaded) JumpTo(new Vec3d(place.X + 0.5, place.InternalY + 0.1, place.Z + 0.5));
        }
        Data.LeftAt = null;
        Data.IsWaitingAsleep = false;
        if (!Data.IsBadlyHurt) entity.AnimManager.StopAnimation(Species.SleepAnimation);
        Data[Trait.Energy] = Math.Max(Data[Trait.Energy], 80f);
    }

    private void LieDown() => entity.AnimManager.StartAnimation(new AnimationMetaData { Code = Species.SleepAnimation, Animation = Species.SleepAnimation, Weight = 10, EaseInSpeed = 4, EaseOutSpeed = 4 }.Init());

    private void Recover()
    {
        Data.HurtUntil = 0;
        entity.AnimManager.StopAnimation(Species.SleepAnimation);
        if (health != null) health.Health = health.MaxHealth;
        Data[Trait.Energy] = 100;
        Obey(BedPlace != null ? CompanionOrder.Home : CompanionOrder.Stay, null);
        Module!.OnRecovered(this);
    }

    // ---- The hand of the player ----

    /// <summary>The click was for the rope, so it is no petting.</summary>
    public void WasUntied() => untiedMs = entity.World.ElapsedMilliseconds;

    public override void OnInteract(EntityAgent byEntity, ItemSlot slot, Vec3d hitPosition, EnumInteractMode mode, ref EnumHandling handled)
    {
        if (mode != EnumInteractMode.Interact || !entity.Alive || byEntity is not EntityPlayer { Player: { } player } person) return;
        bool isFood = Species.Eats(slot.Itemstack), isOwner = Data.IsTame && Data.OwnerUid == player.PlayerUID;
        if (!isFood && !Data.IsTame) return;
        if (CompanionMount.IsForRiding(this, person, slot)) return; // That is up to CompanionMount, which comes next.

        // So the player does not start to eat it instead.
        handled = EnumHandling.PreventSubsequent;
        if (entity.World.ElapsedMilliseconds - untiedMs < 100) return;
        var bucket = slot.Itemstack?.Collectible as BlockLiquidContainerBase;
        bool isWater = bucket != null && DrinkingWater.IsWater(bucket.GetContent(slot.Itemstack!)), isGear = GearInfo.Of(slot.Itemstack).Place != GearPlace.None, opensGear = isOwner && slot.Empty && person.Controls.ShiftKey;
        if (Module == null)
        {
            // On the client: the window and the moving hand. Everything else comes back from the server.
            if (opensGear) entity.Api.ModLoader.GetModSystem<TrksCompanionsModSystem>()?.ShowGear(Data.Id);
            else if (!isFood && !isGear && !isWater && Data.Carried == null && !Data.IsBadlyHurt) MoveHand(person);
            return;
        }
        if (player is not IServerPlayer feeder || opensGear) return;
        if (isFood) Module.Feed(feeder, this, slot);
        else if (isWater) Module.GiveWater(feeder, this, slot, bucket!);
        else if (isGear) Module.PutOn(feeder, this, slot);
        else if (Data.Carried != null && isOwner) Module.HandOver(this);
        else
        {
            var (success, text) = Module.Pet(feeder, this);
            Module.Say(feeder, success, text);
        }
    }

    /// <summary>The game has a movement for petting. It knows one for large and one for small animals.</summary>
    private void MoveHand(EntityPlayer person)
    {
        if (entity.World.ElapsedMilliseconds - pettedMs < CompanionModule.PetEveryMs) return;
        pettedMs = entity.World.ElapsedMilliseconds;
        string animation = entity.SelectionBox.Y2 > 0.8 ? "petlarge" : "petsmall";
        person.StartAnimation(animation);
        entity.World.RegisterCallback(_ => person.StopAnimation(animation), 1400);
    }

    public override WorldInteraction[] GetInteractionHelp(IClientWorldAccessor world, EntitySelection selection, IClientPlayer player, ref EnumHandling handled)
    {
        if (!entity.Alive) return [];
        WorldInteraction Help(string key, ItemStack[]? items = null, string? hotkey = null) => new() { ActionLangCode = $"{TrksCompanionsModSystem.LangDomain}:companion-help-{key}", MouseButton = EnumMouseButton.Right, Itemstacks = items, HotKeyCode = hotkey };

        var foods = ObjectCacheUtil.GetOrCreate(entity.Api, "trkscompanions-food-" + Species.Kind, () => AllItems(world).Where(Species.Eats).ToArray());
        if (!Data.IsTame) return [Help("tame", foods)];
        if (Data.OwnerUid != player.PlayerUID) return [Help("feed", foods), Help("pet")];
        var gear = ObjectCacheUtil.GetOrCreate(entity.Api, $"trkscompanions-gear-{Species.Size}-{Species.Mount}", () => AllItems(world).Where(stack => GearInfo.Of(stack) is { Place: not GearPlace.None } info && Species.CanWear(info)).ToArray());
        bool isForRiding = Species.Mount == MountKind.Own && Gear.Saddle != null && Data.Carried == null && !CompanionLeash.IsOn(entity);
        WorldInteraction[] click = isForRiding ? [Help("ride"), Help("pet", hotkey: "ctrl")] : [Help(Data.Carried != null ? "take" : CompanionLeash.IsOn(entity) ? "untie" : "pet")];
        return [Help("feed", foods), .. click, Help("gear", hotkey: "shift"), Help("puton", gear)];
    }

    private static IEnumerable<ItemStack> AllItems(IClientWorldAccessor world)
        => world.Collectibles.Where(item => item.Code != null && item.CreativeInventoryTabs is { Length: > 0 }).Select(item => new ItemStack(item));

    /// <summary>It holds still and enjoys it, but not while it has something better to do.</summary>
    public void Enjoy(int packet)
    {
        ShowAround(packet);
        if (Mind.Target == null && !Work.IsActive && walk?.IsAsleep != true) Mind.EnjoyFor(2.5);
    }

    // ---- Hearts and sparkles ----

    public const int HeartPacket = 2001, LevelPacket = 2002;

    /// <summary>All players nearby see it.</summary>
    public void ShowAround(int packet) => (entity.Api as ICoreServerAPI)?.Network.BroadcastEntityPacket(entity.EntityId, packet);

    public override void OnReceivedServerPacket(int packetId, SerializedData data, ref EnumHandling handled)
    {
        if (packetId is not (HeartPacket or LevelPacket) || entity.Api is not ICoreClientAPI client) return;
        handled = EnumHandling.PreventSubsequent;
        if (packetId == HeartPacket) CompanionParticles.Heart(client, entity);
        else CompanionParticles.Sparkles(client, entity);
    }

    // ---- What is on it ----

    /// <summary>The first packets belong to the clicks on the places, see InventoryNetworkUtil in the game.</summary>
    public const int OpenGearPacket = 1100;

    public override void OnReceivedClientPacket(IServerPlayer player, int packetId, SerializedData data, ref EnumHandling handled, ref Entity.CachedAccessPerms perms)
    {
        if (Module == null || (packetId >= 1000 && packetId != OpenGearPacket)) return;
        bool mayUse = Module.IsOn && entity.Alive && Data.IsTame && player.PlayerUID == Data.OwnerUid && Gear.IsInReach(player);
        if (packetId == OpenGearPacket)
        {
            handled = EnumHandling.PreventSubsequent;
            if (mayUse) player.InventoryManager.OpenInventory(Gear.Inventory);
        }
        else if (Gear.Inventory.HasOpened(player))
        {
            handled = EnumHandling.PreventSubsequent;
            if (mayUse) Gear.Inventory.InvNetworkUtil.HandleClientPacket(player, packetId, data);
        }
    }

    private void OnGearChanged()
    {
        Gear.Load();
        entity.MarkShapeModified();
    }

    /// <summary>Draws the collar, the saddle and the bag onto the animal.</summary>
    public override void OnTesselation(ref Shape shape, string pathForLogging, ref bool shapeIsCloned, ref string[]? willDeleteElements)
    {
        if (entity.Api is not ICoreClientAPI client) return;
        foreach (var stack in Gear.Worn)
        {
            if (IAttachableToEntity.FromCollectible(stack.Collectible) is not { } gear) continue;
            if (!shapeIsCloned)
            {
                shape = shape.Clone();
                shapeIsCloned = true;
            }
            shape = EntityBehaviorContainer.addGearToShape(client, entity, client.EntityTextureAtlas, shape, stack, gear, Species.Model, pathForLogging, ref willDeleteElements, entity.Properties.Client.Textures);
        }
    }

    // ---- Playing ----

    private const double PlayDistance = 20;

    /// <summary>The nearest own companion that would run after a stick. Works on both sides.</summary>
    public static CompanionBehavior? NearestPlayful(Entity person, string uid)
        => person.World.GetEntitiesAround(person.Pos.XYZ, (float)PlayDistance, 8, other => other.Alive && other.GetBehavior<CompanionBehavior>()?.IsPlayful(uid) == true)
            .MinBy(other => other.Pos.SquareDistanceTo(person.Pos))?.GetBehavior<CompanionBehavior>();

    private bool IsPlayful(string uid) => Data.IsTame && Data.OwnerUid == uid && !Data.IsBadlyHurt && Data.Carried == null && Data[Trait.Energy] >= CompanionWork.EnergyNeeded && !CompanionLeash.IsOn(entity) && Work?.IsActive != true;

    // ---- What everybody sees when they look at it ----

    public override string? GetName(ref EnumHandling handling)
    {
        if (!Data.IsTame || Data.Name == "") return null;
        handling = EnumHandling.PreventDefault;
        return Data.Name;
    }

    public override void GetInfoText(StringBuilder text)
    {
        if (!entity.Alive) return;
        if (Data.IsTame)
        {
            text.AppendLine(CompanionClient.Text("companion-info-owner", Data.OwnerName));
            if (entity.WatchedAttributes.GetInt(PackRoleAttribute) is > 0 and var role) text.AppendLine(CompanionClient.Text(role == 1 ? "companion-info-leads" : "companion-info-watches"));
            if (Data.Carried is { } carried) text.AppendLine(CompanionClient.Text("companion-info-carries", carried.StackSize, carried.GetName()));
            if (Data[Trait.Activity] < Boredom.BoredBelow) text.AppendLine(CompanionClient.Text("companion-info-bored"));
            if (Data.IsWaitingAsleep) text.AppendLine(CompanionClient.Text("companion-info-asleep", Data.OwnerName));
            if (Data.IsExpecting) text.AppendLine(CompanionClient.Text("companion-info-expecting"));
            else if (Data.MealsNeededForYoung > 0 && PenAround != null) text.AppendLine(CompanionClient.Text("companion-info-meals", Data.MealsForYoung, Data.MealsNeededForYoung));
            if (Data.IsBadlyHurt) text.AppendLine(CompanionClient.Text("companion-info-hurt", Math.Ceiling(Data.HurtUntil - Now)));
        }
        else if (entity.Api.ModLoader.GetModSystem<TrksCompanionsModSystem>()?.IsOnForPlayer == true)
        {
            text.AppendLine(CompanionClient.Text("companion-info-level", CompanionClient.Text("companion-taming-" + Species.Taming.ToString().ToLowerInvariant())));
            if (IsStray) text.AppendLine(CompanionClient.Text("companion-info-stray"));
            if (Data.WasBornWithPeople) text.AppendLine(CompanionClient.Text("companion-info-bornhere"));
            if (Data.Taming > 0) text.AppendLine(CompanionClient.Text("companion-info-taming", (int)Data.Taming));
        }
        if (Data.IsTame && entity.Code.Path is var path && (path.EndsWith("-male") || path.EndsWith("-female"))) text.AppendLine(CompanionClient.Text(path.EndsWith("-female") ? "companion-info-female" : "companion-info-male"));
        if (Data.Temperament != Temperament.Unknown) text.AppendLine(CompanionClient.Text("companion-info-temperament", CompanionClient.Text("companion-temperament-" + Data.Temperament.ToString().ToLowerInvariant())));
    }
}
