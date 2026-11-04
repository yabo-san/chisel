using System;

namespace Engine;

/// <summary>
/// The random source gameplay and effects use instead of <see cref="Random.Shared"/>. Scripted
/// test runs reseed it (<see cref="Reseed"/>) so a script gives the same frames every run.
/// </summary>
public static class EngineRandom
{
    public static Random Shared { get; private set; } = Random.Shared;

    public static void Reseed(int seed) => Shared = new Random(seed);
}
