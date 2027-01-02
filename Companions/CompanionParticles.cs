using System;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;

namespace TrksCompanions;

/// <summary>Small signs that something worked. Only on the client.</summary>
public static class CompanionParticles
{
    // Each x is one particle.
    private static readonly string[] HeartRows = [".xx.xx.", "xxxxxxx", "xxxxxxx", ".xxxxx.", "..xxx..", "...x..."];

    /// <summary>A heart above the animal that turns to the player and rises slowly.</summary>
    public static void Heart(ICoreClientAPI client, Entity animal)
    {
        var middle = animal.Pos.XYZ.Add(0, animal.SelectionBox.Y2 + 0.35, 0);
        var watcher = client.World.Player.Entity.Pos;

        // Sideways as the player sees it.
        double x = watcher.X - middle.X, z = watcher.Z - middle.Z, length = Math.Max(0.01, Math.Sqrt(x * x + z * z));
        double rightX = z / length, rightZ = -x / length;
        const double step = 0.055;
        for (int row = 0; row < HeartRows.Length; row++)
        {
            for (int column = 0; column < HeartRows[row].Length; column++)
            {
                if (HeartRows[row][column] != 'x') continue;
                double side = (column - 3) * step, up = (HeartRows.Length / 2.0 - row) * step;
                var place = middle.AddCopy(rightX * side, up, rightZ * side);
                Spawn(client, place, new Vec3f(0, 0.28f, 0), ColorUtil.ToRgba(255, 214, 40, 62), 1.1f, 0.32f, 1, EnumParticleModel.Cube);
            }
        }
    }

    /// <summary>Golden sparks that rise around the animal.</summary>
    public static void Sparkles(ICoreClientAPI client, Entity animal)
    {
        var random = client.World.Rand;
        double width = animal.SelectionBox.XSize * 0.6 + 0.25, height = animal.SelectionBox.Y2;
        for (int i = 0; i < 46; i++)
        {
            double angle = random.NextDouble() * Math.PI * 2;
            var place = animal.Pos.XYZ.Add(Math.Cos(angle) * width, random.NextDouble() * height * 0.8, Math.Sin(angle) * width);
            var speed = new Vec3f((float)Math.Cos(angle) * 0.15f, 0.5f + (float)random.NextDouble() * 0.7f, (float)Math.Sin(angle) * 0.15f);
            Spawn(client, place, speed, ColorUtil.ToRgba(255, 255, 190 + random.Next(50), 60), 0.9f + (float)random.NextDouble() * 0.8f, 0.2f + (float)random.NextDouble() * 0.2f, 200, EnumParticleModel.Quad);
        }
    }

    private static void Spawn(ICoreClientAPI client, Vec3d place, Vec3f speed, int color, float seconds, float size, int glow, EnumParticleModel model)
        => client.World.SpawnParticles(new SimpleParticleProperties(1, 0, color, place, new Vec3d(), speed, new Vec3f(), seconds, 0, size, size, model)
        {
            VertexFlags = glow,
            OpacityEvolve = EvolvingNatFloat.create(EnumTransformFunction.QUADRATIC, -220)
        });
}
