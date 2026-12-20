using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Aumentos;

internal sealed record RiftItem(string Name, bool Available, bool Finished, bool Boots, int Armor, int MagicResist,
    int Health, int AttackDamage, int AbilityPower, decimal Crit, decimal AttackSpeed, bool Mana, bool Sustain);

internal static class RiftItems
{
    private sealed record Catalog(string Patch, Dictionary<int, RiftItem> Items);

    internal static Dictionary<int, RiftItem> Load(string assets, string patch)
    {
        try
        {
            var catalog = Ratings.Read<Catalog>(Path.Combine(assets, "rift-items.json"));
            if (catalog.Patch == patch && catalog.Items is { Count: >= 100 })
                return catalog.Items;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        return [];
    }

    internal static bool IsJungleStarter(int id) => id is >= 1101 and <= 1103 or >= 1105 and <= 1107;

    internal static bool IsSupportItem(int id) => id is 3865 or 3866 or 3867 or 3869 or 3870 or 3871 or 3876 or 3877;

    internal static int BaseId(int id) => id switch
    {
        2421 => 2420, // Guardabrazo Fragmentado
        2530 => 2526, // Diadema Musical
        3040 => 3003, // Abrazo del Serafín
        3042 => 3004, // Muramaná
        3121 => 3119, // Invierno Nórdico
        3168 => 3008,
        3170 => 3009,
        3171 => 3158,
        3172 => 3006,
        3173 => 3111,
        3174 => 3047,
        3175 => 3020,
        _ => id
    };
}
