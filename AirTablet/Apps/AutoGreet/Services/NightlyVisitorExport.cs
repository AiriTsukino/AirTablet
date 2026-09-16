using System.Globalization;
using System.Text;
using AutoGreet.Models;
using Newtonsoft.Json;

namespace AutoGreet.Services;

internal static class NightlyVisitorExport
{
    // Materialize the session before opening the picker so switching venues or resetting
    // the session while it is open cannot change the export being saved.
    public static string Serialize(VenueProfile venue, bool json)
    {
        var session = venue.Session;
        var rows = session.NightlyVisitors
            .GroupBy(v => v.Key.ToString(), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(v => v.LastSeenUtc).First())
            .OrderBy(v => v.Key.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(v => v.Key.World, StringComparer.OrdinalIgnoreCase)
            .Select(v => new
            {
                v.Key.Name,
                v.Key.World,
                v.EnteredUtc,
                v.LastSeenUtc,
                v.Present,
                Greeted = VenueService.ContainsKey(session.Greeted, v.Key),
                Skipped = VenueService.ContainsKey(session.Skipped, v.Key),
                v.ReturningThisSession,
                v.HereWhenArrived,
            }).ToArray();

        if (json)
            return JsonConvert.SerializeObject(new
            {
                Venue = venue.Name,
                SessionId = session.Id,
                session.StartedUtc,
                ExportedUtc = DateTimeOffset.UtcNow,
                Visitors = rows,
            }, Formatting.Indented);

        var csv = new StringBuilder("Venue,SessionId,SessionStartedUtc,Name,World,EnteredUtc,LastSeenUtc,Present,Greeted,Skipped,ReturningThisSession,HereWhenArrived\r\n");
        foreach (var row in rows)
        {
            var fields = new[]
            {
                venue.Name, session.Id.ToString(), session.StartedUtc.ToString("O", CultureInfo.InvariantCulture),
                row.Name, row.World, row.EnteredUtc.ToString("O", CultureInfo.InvariantCulture),
                row.LastSeenUtc.ToString("O", CultureInfo.InvariantCulture), row.Present.ToString(),
                row.Greeted.ToString(), row.Skipped.ToString(), row.ReturningThisSession.ToString(), row.HereWhenArrived.ToString(),
            };
            csv.AppendJoin(',', fields.Select(EscapeCsv)).Append("\r\n");
        }
        return csv.ToString();
    }

    private static string EscapeCsv(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
}
