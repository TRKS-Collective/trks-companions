using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;

namespace TrksCompanions;

/// <summary>
/// Builds the models of collars, bags and saddles from the model of the animal that wears them. There are about 45 kinds of animals, and so
/// every one of them gets gear that fits without a model of its own. Only the client needs it.
/// </summary>
public static class GearShapes
{
    private const string Leather = "leather", Flap = "flap", Strap = "strap", Metal = "metal", Cloth = "cloth";

    private static readonly Dictionary<string, AssetLocation> BagTextures = new()
    {
        [Leather] = new("game:block/leather/plain"), [Flap] = new("game:block/leather/orange"), [Strap] = new("game:block/leather/black"), [Metal] = new("game:block/metal/sheet/tinbronze2"), [Cloth] = new("game:block/cloth/linen/brown")
    };

    /// <summary>The model of an animal as the game draws it.</summary>
    public static Shape? ModelOf(ICoreAPI api, Entity animal)
        => animal.Properties.Client?.LoadedShapeForEntity ?? (animal.Properties.Client?.Shape?.Base is { } place ? Shape.TryGet(api, place.Clone().WithPathPrefixOnce("shapes/").WithPathAppendixOnce(".json")) : null);

    /// <param name="leather">The leather of a collar. Null for the usual colours.</param>
    /// <returns>Null if the model has no part for it.</returns>
    public static Shape? Build(Shape animal, GearPlace place, AnimalSize size, AssetLocation? leather = null)
    {
        var parts = place switch
        {
            GearPlace.Collar => Collar(animal),
            GearPlace.Bag when size == AnimalSize.Large => LargeBag(animal),
            GearPlace.Bag => SmallBag(animal),
            GearPlace.Saddle => Saddle(animal),
            _ => null
        };
        if (parts == null) return null;
        var textures = new Dictionary<string, AssetLocation>(BagTextures);
        if (leather != null) textures[Leather] = leather;
        return new Shape { TextureWidth = 16, TextureHeight = 16, Textures = textures, Elements = [.. parts] };
    }

    // ---- The pieces ----

    /// <summary>A band around the neck right behind the head, with a small tag below.</summary>
    private static List<ShapeElement>? Collar(Shape animal)
    {
        // Piglets have no neck, so they wear it in front of the chest.
        if (Part.Find(animal, "Neck2", "Neck", "Chest") is not { } neck || Part.Find(animal, "Head") is not { } head || neck.Towards(head.Middle) is not { } box) return null;
        double length = box.Length, width = Math.Clamp(length * 0.28, 0.5, 1.6), at = length * (box.Name.StartsWith("neck", StringComparison.OrdinalIgnoreCase) ? 0.5 : 0.85);
        const double gap = 0.3;
        double tag = Math.Clamp(box.Width * 0.3, 0.5, 1.2);
        return
        [
            box.Piece("TrksCollar", Leather, at - width / 2, at + width / 2, -gap, box.Height + gap, -gap, box.Width + gap),
            box.Piece("TrksCollarTag", Metal, at - tag / 2, at + tag / 2, -gap - tag * 1.1, -gap + 0.1, box.Width / 2 - tag / 2, box.Width / 2 + tag / 2)
        ];
    }

    private static Box? BodyOf(Shape animal, params string[] names) => Part.Find(animal, names) is { } body && Part.Find(animal, "Head") is { } head ? body.Along(head.Middle) : null;

    /// <summary>A strap and a small bag on each side.</summary>
    private static List<ShapeElement>? SmallBag(Shape animal)
    {
        if (BodyOf(animal, "Midsection", "body") is not { } body) return null;
        double length = body.Length, high = body.Height, wide = body.Width;
        double from = length * 0.14, to = length * 0.8, thick = Math.Clamp(wide * 0.3, 0.9, 2), bottom = high * 0.32, top = high * 0.84;
        var pieces = new List<ShapeElement>
        {
            body.Piece("TrksBagStrap", Strap, length * 0.36, length * 0.58, -0.25, high + 0.3, -0.25, wide + 0.25),
            body.Piece("TrksBagBlanket", Cloth, from - 0.2, to + 0.2, high * 0.8, high + 0.45, -0.4, wide + 0.4)
        };
        pieces.AddRange(SidePocket(body, "TrksBag", from, to, bottom, top, thick));
        return pieces;
    }

    /// <summary>Two big bags that hang on the sides at the back, and a rolled blanket across.</summary>
    private static List<ShapeElement>? LargeBag(Shape animal)
    {
        // It hangs behind the saddle, so an animal can wear both.
        if (BodyOf(animal, "Rear", "abdomen") is not { } back) return null;
        double length = back.Length, high = back.Height, wide = back.Width;
        double from = length * 0.32, to = length * 0.98, thick = Math.Clamp(wide * 0.32, 1.5, 4), bottom = high * 0.3, top = high * 0.88, roll = Math.Clamp(high * 0.2, 1.2, 3);
        double middle = (from + to) / 2;
        var pieces = new List<ShapeElement>
        {
            back.Piece("TrksBagBlanket", Cloth, from - 0.3, to + 0.3, high * 0.72, high + 0.5, -0.5, wide + 0.5),
            back.Piece("TrksBagStrapA", Strap, from + 0.4, from + 1.1, high * 0.6, high + 0.62, -0.62, wide + 0.62),
            back.Piece("TrksBagStrapB", Strap, to - 1.1, to - 0.4, high * 0.6, high + 0.62, -0.62, wide + 0.62),
            back.Piece("TrksBagRoll", Cloth, middle - roll * 0.55, middle + roll * 0.55, high + 0.45, high + 0.45 + roll, -0.2, wide + 0.2),
            back.Piece("TrksBagRollStrapL", Strap, middle - roll * 0.6, middle + roll * 0.6, high + 0.4, high + 0.5 + roll, wide * 0.2, wide * 0.2 + 0.6),
            back.Piece("TrksBagRollStrapR", Strap, middle - roll * 0.6, middle + roll * 0.6, high + 0.4, high + 0.5 + roll, wide * 0.8 - 0.6, wide * 0.8)
        };
        pieces.AddRange(SidePocket(back, "TrksBag", from, to, bottom, top, thick));
        return pieces;
    }

    private static IEnumerable<ShapeElement> SidePocket(Box body, string name, double from, double to, double bottom, double top, double thick)
    {
        double flap = (top - bottom) * 0.4, middle = (from + to) / 2, buckle = Math.Clamp((to - from) * 0.12, 0.3, 0.6);
        foreach (var (side, inner, outer) in new[] { ("L", -0.3 - thick, -0.3), ("R", body.Width + 0.3, body.Width + 0.3 + thick) })
        {
            double edge = side == "L" ? inner : outer, near = side == "L" ? -0.15 : 0.15;
            yield return body.Piece(name + side, Leather, from, to, bottom, top, inner, outer);
            yield return body.Piece(name + side + "Flap", Flap, from - 0.15, to + 0.15, top - flap, top + 0.15, Math.Min(inner, inner + near), Math.Max(outer, outer + near));
            yield return body.Piece(name + side + "Buckle", Metal, middle - buckle, middle + buckle, top - flap - buckle, top - flap + buckle, edge + near * 1.1 - 0.15, edge + near * 1.1 + 0.15);
        }
    }

    /// <summary>A saddle with a blanket, a girth and stirrups.</summary>
    private static List<ShapeElement>? Saddle(Shape animal)
    {
        if (BodyOf(animal, "Midsection", "body") is not { } body) return null;
        double length = body.Length, high = body.Height, wide = body.Width, at = SeatAt(body);
        double half = Math.Clamp(length * 0.34, 2.4, 3.6), seatL = wide * 0.16, seatR = wide * 0.84, girth = Math.Min(length - 0.9, at + half * 0.35), hang = Math.Max(high * 0.28, high - 9);
        return
        [
            body.Piece("TrksSaddleBlanket", Cloth, at - half - 0.5, at + half + 0.5, high * 0.6, high + 0.35, -0.4, wide + 0.4),
            body.Piece("TrksSaddleGirth", Strap, girth - 0.55, girth + 0.55, -0.3, high + 0.45, -0.5, wide + 0.5),
            body.Piece("TrksSaddleFlap", Leather, at - half * 0.45, at + half * 0.6, high * 0.5, high + 0.7, -0.65, wide + 0.65),
            body.Piece("TrksSaddleSeat", Leather, at - half, at + half, high + 0.3, high + 1.1, seatL, seatR),
            body.Piece("TrksSaddleCantle", Leather, at - half - 0.3, at - half + 0.7, high + 0.3, high + 2.5, wide * 0.24, wide * 0.76),
            body.Piece("TrksSaddlePommel", Leather, at + half - 0.8, at + half + 0.2, high + 0.3, high + 2, wide * 0.34, wide * 0.66),
            body.Piece("TrksSaddleHorn", Metal, at + half - 0.65, at + half + 0.05, high + 2, high + 2.7, wide * 0.5 - 0.35, wide * 0.5 + 0.35),
            body.Piece("TrksStirrupStrapL", Strap, at - 0.1, at + 0.5, hang, high * 0.6, -0.95, -0.6),
            body.Piece("TrksStirrupStrapR", Strap, at - 0.1, at + 0.5, hang, high * 0.6, wide + 0.6, wide + 0.95),
            body.Piece("TrksStirrupL", Metal, at - 0.6, at + 1, hang - 0.5, hang, -1.9, -0.5),
            body.Piece("TrksStirrupR", Metal, at - 0.6, at + 1, hang - 0.5, hang, wide + 0.5, wide + 1.9)
        ];
    }

    private static double SeatAt(Box body) => body.Length * 0.52;

    /// <summary>Where the rider sits: the part of the body, and the place in its own measures.</summary>
    public static (string Element, Vec3d Place)? SeatOf(Shape animal)
        => BodyOf(animal, "Midsection", "body") is { } body ? (body.Name, body.ToLocal(SeatAt(body), body.Height + 0.6, body.Width / 2)) : null;

    // ---- Measures ----

    /// <summary>One part of the model with its place in the whole animal while it stands still.</summary>
    private sealed class Part(ShapeElement element, float[] matrix)
    {
        public static Part? Find(Shape shape, params string[] names)
        {
            foreach (string name in names)
            {
                foreach (var element in shape.Elements)
                {
                    if (Find(element, Mat4f.Create(), name) is { } part) return part;
                }
            }
            return null;
        }

        private static Part? Find(ShapeElement element, float[] parent, string name)
        {
            float[] own = element.GetLocalTransformMatrix(0, Mat4f.Create()), matrix = Mat4f.Create();
            Mat4f.Mul(matrix, parent, own);
            if (element.Name?.Equals(name, StringComparison.OrdinalIgnoreCase) == true && element.From != null && element.To != null) return new Part(element, matrix);
            foreach (var child in element.Children ?? [])
            {
                if (Find(child, matrix, name) is { } part) return part;
            }
            return null;
        }

        private double Size(int axis) => element.To![axis] - element.From![axis];

        /// <summary>Where one of its own directions points in the animal.</summary>
        private Vec3d Direction(int axis) => new Vec3d(matrix[axis * 4], matrix[axis * 4 + 1], matrix[axis * 4 + 2]).Normalize();

        private static double Dot(Vec3d a, Vec3d b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

        public Vec3d Middle
        {
            get
            {
                double x = Size(0) / 32, y = Size(1) / 32, z = Size(2) / 32;
                return new Vec3d(matrix[0] * x + matrix[4] * y + matrix[8] * z + matrix[12], matrix[1] * x + matrix[5] * y + matrix[9] * z + matrix[13], matrix[2] * x + matrix[6] * y + matrix[10] * z + matrix[14]);
            }
        }

        /// <summary>Measured along the line to another place, for example from the neck to the head.</summary>
        public Box? Towards(Vec3d place)
        {
            var line = place.SubCopy(Middle).Normalize();
            int front = Enumerable.Range(0, 3).MaxBy(axis => Math.Abs(Dot(Direction(axis), line)));
            int up = Enumerable.Range(0, 3).Where(axis => axis != front).MaxBy(axis => Math.Abs(Direction(axis).Y));
            return Measured(front, Dot(Direction(front), line) > 0, up);
        }

        /// <summary>Measured from back to front as the animal stands.</summary>
        public Box? Along(Vec3d head)
        {
            var ahead = head.SubCopy(Middle);
            ahead.Y = 0;
            int up = Enumerable.Range(0, 3).MaxBy(axis => Math.Abs(Direction(axis).Y));
            int front = Enumerable.Range(0, 3).Where(axis => axis != up).MaxBy(axis => Math.Abs(Dot(Direction(axis), ahead)));
            return Measured(front, Dot(Direction(front), ahead) > 0, up);
        }

        private Box Measured(int front, bool pointsAhead, int up)
        {
            int side = 3 - front - up;
            return new Box(element.Name!, [front, up, side], [pointsAhead, Direction(up).Y > 0, true], [Size(front), Size(up), Size(side)]);
        }
    }

    /// <summary>
    /// The box of one part of the body, measured from back to front, from bottom to top and across, however the model itself is
    /// turned. All numbers are sixteenths of a block.
    /// </summary>
    private sealed class Box(string name, int[] axes, bool[] ahead, double[] sizes)
    {
        public string Name => name;

        public double Length => sizes[0];

        public double Height => sizes[1];

        public double Width => sizes[2];

        public Vec3d ToLocal(double front, double up, double side)
        {
            double[] given = [front, up, side], local = new double[3];
            for (int i = 0; i < 3; i++) local[axes[i]] = ahead[i] ? given[i] : sizes[i] - given[i];
            return new Vec3d(local[0], local[1], local[2]);
        }

        public ShapeElement Piece(string pieceName, string texture, double back, double front, double bottom, double top, double left, double right)
        {
            Vec3d a = ToLocal(back, bottom, left), b = ToLocal(front, top, right);
            double[] from = [Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Min(a.Z, b.Z)], to = [Math.Max(a.X, b.X), Math.Max(a.Y, b.Y), Math.Max(a.Z, b.Z)];
            var faces = new ShapeElementFace[6];
            foreach (var facing in BlockFacing.ALLFACES)
            {
                double across = facing.Axis == EnumAxis.X ? to[2] - from[2] : to[0] - from[0], down = facing.Axis == EnumAxis.Y ? to[2] - from[2] : to[1] - from[1];
                faces[facing.Index] = new ShapeElementFace { Texture = texture, Uv = [0, 0, (float)Math.Min(16, across * 2), (float)Math.Min(16, down * 2)] };
            }
            return new ShapeElement { Name = pieceName, StepParentName = name, From = from, To = to, FacesResolved = faces };
        }
    }
}
