using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;

namespace TrksCompanions;

/// <summary>
/// Collars, bags and saddles. Wolves and raccoons have models made for them, named in the item under "attachedShapeBySlotCode". For all
/// other animals GearShapes builds one that fits.
/// </summary>
public class ItemCompanionGear : Item, IWearableShapeSupplier
{
    // An animal is drawn anew each time something on it changes, so the finished models are kept.
    private readonly Dictionary<string, Shape?> built = new();

    /// <returns>Null for a model that comes with the mod, then the game looks for it itself.</returns>
    public Shape GetShape(ItemStack stack, Entity forEntity, string texturePrefixCode)
    {
        if (forEntity?.GetBehavior<CompanionBehavior>()?.Species is not { } species || Attributes!["attachableToEntity"]["attachedShapeBySlotCode"][species.Model].Exists) return null!;
        string key = forEntity.Code + "|" + texturePrefixCode;
        if (!built.TryGetValue(key, out var shape))
        {
            var leather = Textures != null && Textures.TryGetValue("leather", out var texture) && GearInfo.Of(stack).Place == GearPlace.Collar ? texture.Base : null;
            shape = GearShapes.ModelOf(api, forEntity) is { } animal ? GearShapes.Build(animal, GearInfo.Of(stack).Place, species.Size, leather) : null;
            built[key] = shape;
        }
        if (shape == null) return null!;
        var gear = shape.Clone();
        gear.TextureSizes = new();
        gear.SubclassForStepParenting(texturePrefixCode);
        gear.ResolveReferences(api.World.Logger, key);
        return gear;
    }

    public override void OnUnloaded(ICoreAPI api)
    {
        built.Clear();
        base.OnUnloaded(api);
    }
}
