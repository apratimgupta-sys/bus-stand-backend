using Microsoft.EntityFrameworkCore;
using RmcBusStand.Api.Data.Entities;
using RmcBusStand.Api.Domain;

namespace RmcBusStand.Api.Data;

/// <summary>
/// Vehicle lookups by registration that try every spelling (<see cref="RegSpellings.Of"/>): rows saved before
/// the format check keep the spelling they were typed in, so JH01AB123 and JH01AB0123 are one vehicle.
/// Buses do not use this; their key match stays exact.
/// </summary>
public static class VehicleLookup
{
    /// <summary>The vehicle saved under any spelling of <paramref name="regNo"/>, the most likely spelling first; null when none.</summary>
    public static async Task<Vehicle?> FindBySpellingAsync(this IQueryable<Vehicle> vehicles, string regNo, CancellationToken ct)
    {
        var spellings = RegSpellings.Of(regNo);
        if (spellings.Count == 0)
            return null;
        var keys = spellings.ToArray();
        var found = await vehicles.Where(v => keys.Contains(v.RegKey)).ToListAsync(ct);
        foreach (var spelling in spellings)
            if (found.FirstOrDefault(v => v.RegKey == spelling) is { } vehicle)
                return vehicle;
        return null;
    }
}
