namespace RmcBusStand.Api.Data;

/// <summary>Seeded vehicle types and their starting fees (stable ids, effective from 2000-01-01).</summary>
public static class VehicleSeed
{
    public static readonly Guid BusIntrastate = Guid.Parse("0197c000-0000-7000-8000-000000000001");
    public static readonly Guid BusInterstate = Guid.Parse("0197c000-0000-7000-8000-000000000002");
    public static readonly Guid Car = Guid.Parse("0197c000-0000-7000-8000-000000000003");
    public static readonly Guid GoodsVehicle = Guid.Parse("0197c000-0000-7000-8000-000000000004");
    public static readonly Guid Tempo = Guid.Parse("0197c000-0000-7000-8000-000000000005");
    public static readonly Guid Bike = Guid.Parse("0197c000-0000-7000-8000-000000000006");

    public static readonly Guid[] TypeIds = [BusIntrastate, BusInterstate, Car, GoodsVehicle, Tempo, Bike];

    public static readonly DateOnly FeeEffectiveFrom = new(2000, 1, 1);
    public static readonly DateTimeOffset SeededAt = new(2026, 12, 8, 0, 0, 0, TimeSpan.Zero);

    /// <summary>(type id, name, sort order, fee in rupees, fee row id)</summary>
    public static readonly (Guid Id, string Name, int SortOrder, decimal Fee, Guid FeeId)[] Types =
    [
        (BusIntrastate, "Bus (intrastate)", 1, 150m, Guid.Parse("0197c000-0000-7000-8000-0000000000f1")),
        (BusInterstate, "Bus (interstate)", 2, 150m, Guid.Parse("0197c000-0000-7000-8000-0000000000f2")),
        (Car, "Car", 3, 50m, Guid.Parse("0197c000-0000-7000-8000-0000000000f3")),
        (GoodsVehicle, "Goods vehicle", 4, 50m, Guid.Parse("0197c000-0000-7000-8000-0000000000f4")),
        (Tempo, "Tempo", 5, 20m, Guid.Parse("0197c000-0000-7000-8000-0000000000f5")),
        (Bike, "Bike", 6, 20m, Guid.Parse("0197c000-0000-7000-8000-0000000000f6")),
    ];
}
