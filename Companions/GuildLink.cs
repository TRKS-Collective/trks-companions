using Vintagestory.API.Common;
using Vintagestory.API.Util;

namespace TrksCompanions;

/// <summary>TRKS Guilds puts a function into the ObjectCache of the game that says whether two players are in the same guild. So neither mod needs the other one.</summary>
public static class GuildLink
{
    /// <summary>TRKS Guilds uses the same name, never rename it.</summary>
    public const string Key = "trksguilds-sameguild";

    public static bool IsThere(ICoreAPI api) => api.ObjectCache.ContainsKey(Key);

    /// <summary>False without TRKS Guilds.</summary>
    public static bool AreInSameGuild(ICoreAPI api, string uid, string otherUid)
        => api.ObjectCache.TryGetValue(Key, out object? found) && found is System.Func<string, string, bool> ask && ask(uid, otherUid);
}
