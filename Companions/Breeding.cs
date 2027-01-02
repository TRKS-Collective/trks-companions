using System;
using System.Linq;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.GameContent;

namespace TrksCompanions;

/// <summary>
/// Young ones of companions. The game does the breeding itself, also for the kinds to which our patch gives the same behaviour. This
/// adds what it does not know: meals from our bowls and troughs count, it only happens in a pen, and the owner hears about it. The
/// young are not tame. Only runs on the server.
/// </summary>
public class Breeding
{
    /// <summary>The father only has to be well fed, the game asks for one portion.</summary>
    private const float EnoughForFathers = 3;

    /// <summary>The game lets every new animal wait up to 24 days. Whoever is well kept is ready sooner the first time.</summary>
    private const double DaysToFirstLitter = 6;

    private readonly CompanionBehavior companion;
    private readonly EntityAgent animal;

    public Breeding(CompanionBehavior companion, EntityAgent animal)
    {
        this.companion = companion;
        this.animal = animal;
    }

    private EntityBehaviorMultiply? Motherhood => animal.GetBehavior<EntityBehaviorMultiply>();

    /// <summary>The game asks this before an animal of ours gets pregnant.</summary>
    public bool MayHappen
    {
        get
        {
            if (companion.Module is not { IsOn: true } module) return false;
            if (!companion.Data.IsTame) return companion.IsUsedToPeople || !companion.Species.OnlyBredByPlayers;
            if (!module.Config.Breeding || companion.IsProtected || companion.Data.IsBadlyHurt || companion.PenAround is not { } pen) return false;
            var animals = animal.World.GetEntitiesAround(animal.Pos.XYZ, 24, 6, other => other is EntityAgent { Alive: true } and not EntityPlayer && pen.Contains(other.Pos.XYZ));
            return animals.Sum(NeedsRoomFor) < pen.Room;
        }
    }

    /// <summary>A bear needs as much room as two wolves.</summary>
    private static int NeedsRoomFor(Entity other) => other.GetBehavior<CompanionBehavior>()?.Species.Size == AnimalSize.Large ? 2 : 1;

    /// <summary>It ate something good. In a pen this counts for having young ones, as if it had eaten from a trough of the game.</summary>
    public void OnMeal()
    {
        if (companion.Species.IsYoung || companion.Module?.Config.Breeding != true || companion.PenAround == null) return;
        float enough = Motherhood?.PortionsEatenForMultiply ?? EnoughForFathers;
        if (animal.WatchedAttributes.GetTreeAttribute("hunger") is not { } hunger) animal.WatchedAttributes["hunger"] = hunger = new TreeAttribute();
        float eaten = hunger.GetFloat("saturation");
        if (Motherhood is { TotalDaysLastBirth: < 0 } mother) mother.TotalDaysCooldownUntil = Math.Min(mother.TotalDaysCooldownUntil, animal.World.Calendar.TotalDays + DaysToFirstLitter);
        if (eaten >= enough) return;
        hunger.SetFloat("saturation", eaten + 1);
        animal.WatchedAttributes.SetBool("doesEat", true);
        animal.WatchedAttributes.MarkPathDirty("hunger");
    }

    /// <summary>Every few seconds: tells the owner what is new, and keeps what players see when they look at it.</summary>
    public void Watch()
    {
        if (Motherhood is not { } motherhood) return;
        int eaten = (int)Math.Min(motherhood.PortionsEatenForMultiply, animal.WatchedAttributes.GetTreeAttribute("hunger")?.GetFloat("saturation") ?? 0);
        if (companion.Data.MealsForYoung != eaten) companion.Data.MealsForYoung = eaten;
        if (companion.Data.MealsNeededForYoung != (int)motherhood.PortionsEatenForMultiply) companion.Data.MealsNeededForYoung = (int)motherhood.PortionsEatenForMultiply;
        if (motherhood.IsPregnant == companion.Data.IsExpecting) return;
        companion.Data.IsExpecting = motherhood.IsPregnant;
        if (motherhood.IsPregnant) companion.Module!.OnExpecting(companion);
        else if (Children() is > 0 and var children) companion.Module!.OnBorn(companion, children);
    }

    /// <summary>The ones that were just born.</summary>
    private int Children()
    {
        double now = animal.World.Calendar.TotalDays;
        return animal.World.GetEntitiesAround(animal.Pos.XYZ, 20, 8, other => other.Alive && other.WatchedAttributes.GetLong("motherId", -1) == animal.LogicalId && now - other.WatchedAttributes.GetDouble("birthTotalDays") < 1).Length;
    }

    /// <summary>A newborn checks once if its mother is a companion.</summary>
    public void LookForMother()
    {
        long id = animal.WatchedAttributes.GetLong("motherId", -1);
        if (id < 0 || companion.Data.IsTame) return;
        var mother = animal.World.GetNearestEntity(animal.Pos.XYZ, 8, 4, other => other != animal && other.LogicalId == id)?.GetBehavior<CompanionBehavior>();
        if (mother is { Data.IsTame: true } or { Data.WasBornWithPeople: true }) companion.Data.WasBornWithPeople = true;
    }

    /// <summary>For admins who want to try it out.</summary>
    /// <returns>False if it cannot have young ones.</returns>
    public bool GiveBirthNow()
    {
        if (Motherhood is not { } motherhood) return false;
        motherhood.TestCommand("");
        if (Children() is > 0 and var children) companion.Module!.OnBorn(companion, children);
        companion.Data.IsExpecting = false;
        return true;
    }
}

/// <summary>Asks Breeding before the game lets one of our animals get pregnant.</summary>
public static class BreedingPatch
{
    private const string HarmonyId = "trkscompanions-breeding";

    public static void Start(ILogger logger)
    {
        try
        {
            new Harmony(HarmonyId).Patch(AccessTools.Method(typeof(EntityBehaviorMultiply), "TryGetPregnant"), prefix: new HarmonyMethod(typeof(BreedingPatch), nameof(BeforeTryGetPregnant)));
        }
        catch (Exception e)
        {
            logger.Warning("Companions can have young ones without a pen, this game version may not be supported: {0}", e.Message);
        }
    }

    public static void Stop() => new Harmony(HarmonyId).UnpatchAll(HarmonyId);

    private static bool BeforeTryGetPregnant(EntityBehaviorMultiply __instance, ref bool __result)
    {
        if (__instance.entity.GetBehavior<CompanionBehavior>()?.Breeding is not { MayHappen: false }) return true;
        __result = false;
        return false;
    }
}
