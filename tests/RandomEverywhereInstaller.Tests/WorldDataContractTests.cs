using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using RandomEverywhereInstaller.Infrastructure.WorldData;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static void WorldNumericFidelity()
    {
        const decimal latitude = 46.123456789012345678901234567m;
        const decimal longitude = 7.000000000000000000000000001m;
        var culture = CultureInfo.CurrentCulture;
        try
        {
            foreach (var name in new[] { "en-US", "it-IT", "de-DE" })
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name);
                const string numbers = "[9007199254740993,46.123456789012345678901234567,7.000000000000000000000000001,1.2345678901234567E+100]";
                using var compact = JsonDocument.Parse(Js.Compact(Js.Parse(numbers)));
                Equal(9007199254740993L, compact.RootElement[0].GetInt64());
                Equal(latitude, compact.RootElement[1].GetDecimal());
                Equal(longitude, compact.RootElement[2].GetDecimal());
                Equal(1.2345678901234567E+100, compact.RootElement[3].GetDouble());
                var records = SharedData.ParseRecords(Encoding.UTF8.GetBytes("[[46.123456789012345678901234567,7.000000000000000000000000001,\"Precision\",\"TEST\",\"TS\"]]"));
                using var output = JsonDocument.Parse(Js.Records(records));
                Equal(latitude, output.RootElement[0][0].GetDecimal());
                Equal(longitude, output.RootElement[0][1].GetDecimal());

                using var f = new WorldFixture();
                File.WriteAllText(f.Database, Js.Records(records));
                f.Service.SaveAsync(AirportEntry).GetAwaiter().GetResult();
                var change = f.Service.Plan(f.Community, false).Changes.Single();
                using var planned = JsonDocument.Parse(change.After);
                Equal(latitude, planned.RootElement[0][0].GetDecimal());
                Equal(longitude, planned.RootElement[0][1].GetDecimal());
                True(File.ReadAllBytes(f.Database).SequenceEqual(change.Before), "Planning changed the numeric source database.");
                True(WorldDb.ParseNumber("46,125", out var comma) && comma == 46.125, "Decimal comma depends on OS culture.");
                True(WorldDb.ParseNumber("46.125", out var dot) && dot == 46.125, "Decimal point depends on OS culture.");
            }
        }
        finally { CultureInfo.CurrentCulture = culture; }
    }

    private static void WorldDatabaseDedupContract()
    {
        static IList Record(double metres, params string[] names) => new List<object>
            { metres / 6371000 * 180 / Math.PI, 0d }.Concat(names.Cast<object>()).ToList();
        var existing = Record(0, "Hospital", "Pad");
        var near = Record(29.9, "HOSPITAL", "PAD");
        var beyond = Record(30.1, "Hospital", "Pad");
        var different = Record(0, "Hospital", "Other pad");
        var delta = new SharedData.Delta { Add = [near, beyond, different, different] };
        var result = SharedData.ApplyDelta([existing], delta, out var added, out var removed);
        Equal(2, added); Equal(0, removed); Equal(3, result.Count);
        True(ReferenceEquals(existing, result[0]), "Dedup replaced the authoritative original record.");
        var replay = SharedData.ApplyDelta(result, delta, out added, out removed);
        Equal(0, added); Equal(0, removed); Equal(3, replay.Count);

        var removal = new SharedData.Delta
        {
            Remove = [new SharedData.Rule { Lat = 0, Lon = 0, Radius = 30, Name = "pAd" }],
            Add = [Record(0, "Hospital", "Replacement")]
        };
        var replaced = SharedData.ApplyDelta(result, removal, out added, out removed);
        Equal(1, removed); Equal(1, added); Equal(3, replaced.Count);
        True(replaced.Any(record => ReferenceEquals(record, beyond)) && replaced.Any(record => ReferenceEquals(record, different)),
            "Named removal affected out-of-radius or nonmatching records.");
    }

    private static void WorldPrintableAsciiContract()
    {
        using var f = new WorldFixture();
        var printable = new string(Enumerable.Range(32, 95).Select(value => (char)value).ToArray());
        Equal(0, WorldDb.Check("name", printable).Count);
        var accepted = AirportEntry with { Json = JsonSerializer.Serialize(new object[] { 46.5, 7.5, printable, "ASCI", "OK" }) };
        f.Service.SaveAsync(accepted).GetAwaiter().GetResult();
        var original = File.ReadAllBytes(Path.Combine(f.Storage, "local.json"));
        foreach (var text in new[] { "control\0", "line\nfeed", "tab\tname", "delete\u007f", "Dübendorf", "patient😀", "unknown中" })
        {
            var input = AirportEntry with { Json = JsonSerializer.Serialize(new object[] { 46.9, 7.9, text, "BAD", "BD" }) };
            RejectWorld(() => f.Service.SaveAsync(input).GetAwaiter().GetResult());
            True(original.SequenceEqual(File.ReadAllBytes(Path.Combine(f.Storage, "local.json"))), "Invalid text was silently converted or partially saved.");
        }
        Equal("Dubendorf ss", WorldDb.Replace("Dübendorf ß"));
        Equal("unknown中", WorldDb.Replace("unknown中"));
        var emoji = WorldDb.Check("patient", "A😀B").Single();
        Equal(0x1f600, emoji.CodePoint); Equal(2, emoji.Position); Equal(string.Empty, emoji.Suggest);
        True(f.Service.Entries().Single().Json == accepted.Json, "Explicit ASCII validation changed approved input text.");
    }

    private static void WorldDedupKeepsDistinctTextFields()
    {
        // Separators are valid printable ASCII inside a field. Different field
        // tuples must not collapse to the same concatenated deduplication key.
        IList first = new List<object> { 46d, 7d, "Hospital|West", "Pad" };
        IList second = new List<object> { 46d, 7d, "Hospital", "West|Pad" };
        var result = SharedData.ApplyDelta([first], new SharedData.Delta { Add = [second] }, out var added, out _);
        Equal(1, added); Equal(2, result.Count);
    }
}
