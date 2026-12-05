using System.Collections.Concurrent;
using System.Globalization;
using MarkUp.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace MarkUp.Api;

/// <summary>
/// Location tracking during a beat.
/// The phone records GPS points while the app is open (Start beat .. End beat) and uploads them in batches.
/// Points are stored in one Google Sheets tab per day ("Track_yyyy-MM-dd") so each day stays small;
/// tabs older than the retention period are deleted by <see cref="TrackingCleanupService"/>.
/// The latest point of each salesperson is also kept in memory for the live map.
/// </summary>
public sealed class TrackingService
{
    public const string TabPrefix = "Track_";

    /// <summary>Delivery-trip points: one tab per day, "Trip_yyyy-MM-dd".</summary>
    public const string TripTabPrefix = "Trip_";

    private static readonly string[] Header = { "UserId", "Kind", "Time", "Lat", "Lng", "Accuracy", "BeatId" };
    private static readonly string[] TripHeader = { "TripId", "VehicleId", "UserId", "Kind", "Time", "Lat", "Lng", "Accuracy" };
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>Points less accurate than this are kept but not drawn on the route.</summary>
    private const double RouteAccuracyLimit = 100;

    /// <summary>Points less accurate than this are not stored at all.</summary>
    private const double StoreAccuracyLimit = 1000;

    /// <summary>A gap longer than this between two points is shown as "not tracked".</summary>
    public const int GapMinutes = 5;

    private sealed record LivePoint(string Kind, DateTime At, double Lat, double Lng, double Accuracy, string BeatId);

    private readonly SheetStore _store;
    private readonly MasterData _masters;
    private readonly AppClock _clock;
    private readonly AppOptions _app;
    private readonly ConcurrentDictionary<string, LivePoint> _live = new();
    /// <summary>Latest point of each running delivery trip (key = TripId).</summary>
    private readonly ConcurrentDictionary<string, LivePoint> _liveTrips = new();
    private readonly SemaphoreSlim _seedLock = new(1, 1);
    private DateOnly _seededFor;
    private DateOnly _tripsSeededFor;

    public TrackingService(SheetStore store, MasterData masters, AppClock clock, IOptions<AppOptions> app)
    {
        _store = store;
        _masters = masters;
        _clock = clock;
        _app = app.Value;
    }

    public static string TabFor(DateOnly date) => TabPrefix + date.ToString("yyyy-MM-dd", Inv);
    public static string TripTabFor(DateOnly date) => TripTabPrefix + date.ToString("yyyy-MM-dd", Inv);

    // ------------------------------------------------------------------ Upload (salesperson)

    /// <param name="beatAllowed">True for salespeople (beat route). Drivers only send delivery-trip points.</param>
    public async Task<TrackUploadResult> UploadAsync(string userId, TrackUploadRequest req, bool beatAllowed = true)
    {
        var result = new TrackUploadResult();
        var now = _clock.Now;
        var oldest = now.AddDays(-Math.Max(1, _app.MaxOfflineDays));
        var byDay = new Dictionary<DateOnly, List<IList<object>>>();
        var tripByDay = new Dictionary<DateOnly, List<IList<object>>>();
        LivePoint? latest = null;
        var latestTrip = new Dictionary<string, LivePoint>();

        // Trips this user is part of (driver, salesperson or the one who started it).
        Dictionary<string, Trip>? myTrips = null;
        if ((req.Points ?? new List<TrackPointRequest>()).Any(p => !string.IsNullOrWhiteSpace(p.TripId)))
        {
            myTrips = (await _store.GetAllAsync<Trip>())
                .Where(t => t.StartedByUserId == userId || t.DriverUserId == userId || t.SalesUserId == userId)
                .ToDictionary(t => t.Id);
        }

        foreach (var p in req.Points ?? new List<TrackPointRequest>())
        {
            if (string.IsNullOrWhiteSpace(p.Id)) continue;
            result.DoneIds.Add(p.Id);

            var valid = TrackKinds.IsValid(p.Kind)
                        && !double.IsNaN(p.Lat) && !double.IsNaN(p.Lng)
                        && p.Lat is >= -90 and <= 90 && p.Lng is >= -180 and <= 180
                        && !(p.Lat == 0 && p.Lng == 0)
                        && p.Accuracy >= 0 && p.Accuracy <= StoreAccuracyLimit
                        && p.CapturedAt != default && p.CapturedAt <= now.AddMinutes(10) && p.CapturedAt >= oldest;

            var tripId = (p.TripId ?? "").Trim();
            Trip? trip = null;
            if (tripId.Length > 0) myTrips?.TryGetValue(tripId, out trip);
            var beatId = (p.BeatId ?? "").Trim();

            // Beat route: salespeople only; a trip-only point (no beat) from a salesperson stays out of the beat route.
            var toBeat = beatAllowed && (tripId.Length == 0 || beatId.Length > 0);
            var toTrip = trip != null;

            if (!valid || (!toBeat && !toTrip))
            {
                result.Dropped++;
                continue;
            }

            var at = new DateTime(p.CapturedAt.Year, p.CapturedAt.Month, p.CapturedAt.Day,
                p.CapturedAt.Hour, p.CapturedAt.Minute, p.CapturedAt.Second, DateTimeKind.Unspecified);
            var day = DateOnly.FromDateTime(at);
            var time = at.ToString("yyyy-MM-dd HH:mm:ss", Inv);
            var lat = Math.Round(p.Lat, 6).ToString("R", Inv);
            var lng = Math.Round(p.Lng, 6).ToString("R", Inv);
            var acc = Math.Round(p.Accuracy).ToString(Inv);

            if (toBeat)
            {
                if (!byDay.TryGetValue(day, out var rows)) byDay[day] = rows = new List<IList<object>>();
                rows.Add(new List<object> { userId, p.Kind, time, lat, lng, acc, beatId });
                if (latest == null || at >= latest.At)
                    latest = new LivePoint(p.Kind, at, p.Lat, p.Lng, p.Accuracy, beatId);
            }

            if (toTrip)
            {
                if (!tripByDay.TryGetValue(day, out var rows)) tripByDay[day] = rows = new List<IList<object>>();
                rows.Add(new List<object> { trip!.Id, trip.VehicleId, userId, p.Kind, time, lat, lng, acc });
                if (!latestTrip.TryGetValue(trip.Id, out var lt) || at >= lt.At)
                    latestTrip[trip.Id] = new LivePoint(p.Kind, at, p.Lat, p.Lng, p.Accuracy, "");
            }
            result.Saved++;
        }

        foreach (var (day, rows) in byDay.OrderBy(d => d.Key))
            await _store.AppendRawAsync(TabFor(day), Header, rows);
        foreach (var (day, rows) in tripByDay.OrderBy(d => d.Key))
            await _store.AppendRawAsync(TripTabFor(day), TripHeader, rows);

        if (latest != null && DateOnly.FromDateTime(latest.At) == _clock.Today)
        {
            _live.AddOrUpdate(userId, latest, (_, old) => latest.At >= old.At ? latest : old);
        }
        foreach (var (tripId, point) in latestTrip)
        {
            _liveTrips.AddOrUpdate(tripId, point, (_, old) => point.At >= old.At ? point : old);
        }
        return result;
    }

    // ------------------------------------------------------------------ Delivery trip points

    /// <summary>All stored points of one trip, oldest first (reads the Trip_ tab of each day the trip ran).</summary>
    private async Task<List<LivePoint>> TripPointsAsync(Trip trip)
    {
        var last = DateOnly.TryParseExact(trip.EndDate, "yyyy-MM-dd", Inv, DateTimeStyles.None, out var end) ? end : _clock.Today;
        if (last < trip.Date) last = trip.Date;
        if (last.DayNumber - trip.Date.DayNumber > 7) last = trip.Date.AddDays(7);

        var points = new List<LivePoint>();
        var seen = new HashSet<string>();
        for (var d = trip.Date; d <= last; d = d.AddDays(1))
        {
            foreach (var row in await _store.ReadRawAsync(TripTabFor(d), TripHeader.Length))
            {
                if (row[0] != trip.Id) continue;
                if (!DateTime.TryParseExact(row[4], "yyyy-MM-dd HH:mm:ss", Inv, DateTimeStyles.None, out var at)) continue;
                if (!double.TryParse(row[5], NumberStyles.Float, Inv, out var lat)) continue;
                if (!double.TryParse(row[6], NumberStyles.Float, Inv, out var lng)) continue;
                double.TryParse(row[7], NumberStyles.Float, Inv, out var acc);
                // Two phones on the same trip (driver + salesperson) can send the same moment twice.
                if (!seen.Add($"{row[3]}|{at:O}|{row[2]}")) continue;
                points.Add(new LivePoint(row[3], at, lat, lng, acc, ""));
            }
        }
        points.Sort((a, b) => a.At.CompareTo(b.At));
        return points;
    }

    /// <summary>Distance driven on a trip, skipping gaps and GPS glitches.</summary>
    public async Task<decimal> TripDistanceKmAsync(Trip trip)
    {
        var pts = (await TripPointsAsync(trip)).Where(p => p.Kind != TrackKinds.Point || p.Accuracy <= RouteAccuracyLimit).ToList();
        var (km, _) = Measure(pts);
        return Math.Round((decimal)km, 1);
    }

    /// <summary>Kilometres and tracked minutes along a list of points (sorted by time).</summary>
    private static (double Km, double Minutes) Measure(List<LivePoint> pts)
    {
        double km = 0, minutes = 0;
        for (var i = 1; i < pts.Count; i++)
        {
            var a = pts[i - 1];
            var b = pts[i];
            if (a.Kind == TrackKinds.End) continue;
            var mins = (b.At - a.At).TotalMinutes;
            if (mins <= 0 || mins > GapMinutes) continue;
            var d = DistanceKm(a.Lat, a.Lng, b.Lat, b.Lng);
            if (d / (mins / 60.0) > 150) continue;
            km += d;
            minutes += mins;
        }
        return (km, minutes);
    }

    // ------------------------------------------------------------------ Vehicles on running trips (admin)

    public async Task<List<LiveVehicle>> LiveVehiclesAsync()
    {
        var running = (await _store.GetAllAsync<Trip>()).Where(x => x.Status == TripStatus.Active).ToList();
        await SeedTripsAsync(running);
        var now = _clock.Now;
        var m = await _masters.LoadAsync();
        var vehicles = (await _store.GetAllAsync<Vehicle>()).ToDictionary(v => v.Id);
        var orders = await _store.GetAllAsync<Order>();

        var list = new List<LiveVehicle>();
        foreach (var t in running.OrderBy(x => x.Date).ThenBy(x => x.StartTime))
        {
            var view = TripService.ToView(t, m, vehicles, orders);
            var item = new LiveVehicle
            {
                TripId = t.Id,
                VehicleId = t.VehicleId,
                VehicleNumber = view.VehicleNumber,
                VehicleName = view.VehicleName,
                DriverName = view.DriverName,
                SalesName = view.SalesName,
                Date = t.Date,
                StartTime = t.StartTime,
                DeliveredCount = view.DeliveredCount
            };
            if (_liveTrips.TryGetValue(t.Id, out var p))
            {
                item.HasLocation = true;
                item.Lat = p.Lat;
                item.Lng = p.Lng;
                item.Accuracy = Math.Round(p.Accuracy);
                item.LastSeen = p.At.ToString(p.At.Date == now.Date ? "HH:mm" : "dd MMM HH:mm", Inv);
                item.MinutesAgo = Math.Max(0, (int)(now - p.At).TotalMinutes);
                item.IsTracking = p.Kind != TrackKinds.End && item.MinutesAgo <= 10;
            }
            else if (t.StartLat != 0 || t.StartLng != 0)
            {
                // No points yet (e.g. after a server restart before the seed found any): show where it started.
                item.HasLocation = true;
                item.Lat = t.StartLat;
                item.Lng = t.StartLng;
                item.LastSeen = t.StartTime;
                var start = t.Date.ToDateTime(TimeOnly.TryParseExact(t.StartTime, "HH:mm", Inv, DateTimeStyles.None, out var st) ? st : TimeOnly.MinValue);
                item.MinutesAgo = Math.Max(0, (int)(now - start).TotalMinutes);
            }
            list.Add(item);
        }
        return list;
    }

    /// <summary>After a restart the in-memory trip positions are empty: fill them once a day from the Trip_ tabs.</summary>
    private async Task SeedTripsAsync(List<Trip> running)
    {
        var today = _clock.Today;
        if (_tripsSeededFor == today || running.Count == 0) return;
        await _seedLock.WaitAsync();
        try
        {
            if (_tripsSeededFor == today) return;
            foreach (var t in running.Where(x => !_liveTrips.ContainsKey(x.Id)))
            {
                var pts = await TripPointsAsync(t);
                if (pts.Count > 0) _liveTrips[t.Id] = pts[^1];
            }
            var runningIds = running.Select(x => x.Id).ToHashSet();
            foreach (var key in _liveTrips.Keys.Where(k => !runningIds.Contains(k)).ToList())
                _liveTrips.TryRemove(key, out _);
            _tripsSeededFor = today;
        }
        finally
        {
            _seedLock.Release();
        }
    }

    public async Task<TripRouteView> TripRouteAsync(string tripId)
    {
        var trip = await _store.FindAsync<Trip>(tripId) ?? throw AppException.NotFound("Trip not found.");
        var m = await _masters.LoadAsync();
        var vehicles = (await _store.GetAllAsync<Vehicle>()).ToDictionary(v => v.Id);
        var orders = await _store.GetAllAsync<Order>();

        var pts = (await TripPointsAsync(trip)).Where(p => p.Kind != TrackKinds.Point || p.Accuracy <= RouteAccuracyLimit).ToList();
        var (km, minutes) = Measure(pts);

        return new TripRouteView
        {
            Trip = TripService.ToView(trip, m, vehicles, orders),
            Points = pts.Select(p => new RoutePoint
            {
                Time = p.At.ToString("HH:mm:ss", Inv),
                Kind = p.Kind,
                Lat = p.Lat,
                Lng = p.Lng,
                Accuracy = Math.Round(p.Accuracy)
            }).ToList(),
            Deliveries = orders.Where(o => o.DeliveryTripId == trip.Id)
                .OrderBy(o => o.DeliveredAt, StringComparer.Ordinal)
                .Select(o =>
                {
                    m.Parties.TryGetValue(o.PartyId, out var party);
                    var hasGps = o.DeliveryLat != 0 || o.DeliveryLng != 0;
                    return new TripDelivery
                    {
                        OrderId = o.Id,
                        OrderNo = o.OrderNo,
                        PartyName = party?.Name ?? "",
                        Time = o.DeliveredAt.Length >= 16 ? o.DeliveredAt[11..16] : o.DeliveredAt,
                        // Where it was tapped; the shop's location when the phone had no GPS.
                        Lat = hasGps ? o.DeliveryLat : party?.Lat ?? 0,
                        Lng = hasGps ? o.DeliveryLng : party?.Lng ?? 0,
                        TotalValue = o.TotalValue
                    };
                }).ToList(),
            DistanceKm = trip.Status == TripStatus.Completed && trip.DistanceKm > 0 ? trip.DistanceKm : Math.Round((decimal)km, 1),
            TrackedMinutes = (int)Math.Round(minutes),
            FirstTime = pts.FirstOrDefault()?.At.ToString("HH:mm", Inv) ?? "",
            LastTime = pts.LastOrDefault()?.At.ToString("HH:mm", Inv) ?? ""
        };
    }

    // ------------------------------------------------------------------ Live map (admin)

    public async Task<List<LiveLocation>> LiveAsync()
    {
        await SeedTodayAsync();
        var today = _clock.Today;
        var now = _clock.Now;
        var m = await _masters.LoadAsync();

        var visits = (await _store.GetAllAsync<Visit>()).Where(v => v.Date == today).ToList();
        var attendance = (await _store.GetAllAsync<Attendance>()).Where(a => a.Date == today).ToList();

        var list = new List<LiveLocation>();
        foreach (var u in m.Users.Values.Where(u => u.IsActive && u.Role == Roles.Sales).OrderBy(u => u.Name))
        {
            var beats = m.Beats.Values.Where(b => b.IsActive && b.AssignedUserId == u.Id).Select(b => b.Name).OrderBy(n => n);
            var item = new LiveLocation
            {
                UserId = u.Id,
                Name = u.Name,
                Phone = u.Phone,
                BeatNames = string.Join(", ", beats),
                AttendanceToday = attendance.Any(a => a.UserId == u.Id),
                VisitsToday = visits.Count(v => v.UserId == u.Id),
                OrdersToday = visits.Count(v => v.UserId == u.Id && v.IsProductive)
            };

            if (_live.TryGetValue(u.Id, out var p) && DateOnly.FromDateTime(p.At) == today)
            {
                item.HasLocation = true;
                item.Lat = p.Lat;
                item.Lng = p.Lng;
                item.Accuracy = Math.Round(p.Accuracy);
                item.LastSeen = p.At.ToString("HH:mm", Inv);
                item.MinutesAgo = Math.Max(0, (int)(now - p.At).TotalMinutes);
                item.IsTracking = p.Kind != TrackKinds.End && item.MinutesAgo <= 10;
            }
            list.Add(item);
        }
        return list;
    }

    /// <summary>After a restart the in-memory positions are empty: fill them once from today's tab.</summary>
    private async Task SeedTodayAsync()
    {
        var today = _clock.Today;
        if (_seededFor == today) return;
        await _seedLock.WaitAsync();
        try
        {
            if (_seededFor == today) return;
            foreach (var row in await _store.ReadRawAsync(TabFor(today), Header.Length))
            {
                if (!TryParse(row, out var userId, out var point)) continue;
                _live.AddOrUpdate(userId, point, (_, old) => point.At >= old.At ? point : old);
            }
            foreach (var key in _live.Where(kv => DateOnly.FromDateTime(kv.Value.At) != today).Select(kv => kv.Key).ToList())
                _live.TryRemove(key, out _);
            _seededFor = today;
        }
        finally
        {
            _seedLock.Release();
        }
    }

    // ------------------------------------------------------------------ Route of one day (admin)

    public async Task<RouteView> RouteAsync(string userId, DateOnly date)
    {
        var m = await _masters.LoadAsync();
        if (!m.Users.TryGetValue(userId, out var user)) throw AppException.NotFound("Salesperson not found.");

        var points = new List<LivePoint>();
        var seen = new HashSet<string>();
        foreach (var row in await _store.ReadRawAsync(TabFor(date), Header.Length))
        {
            if (!TryParse(row, out var rowUser, out var p) || rowUser != userId) continue;
            if (!seen.Add($"{p.Kind}|{p.At:O}")) continue; // a batch that was sent twice
            points.Add(p);
        }
        points.Sort((a, b) => a.At.CompareTo(b.At));

        var routePoints = points.Where(p => p.Kind != TrackKinds.Point || p.Accuracy <= RouteAccuracyLimit).ToList();

        var visits = (await _store.GetAllAsync<Visit>())
            .Where(v => v.UserId == userId && v.Date == date)
            .OrderBy(v => v.Time).ToList();
        var orders = (await _store.GetAllAsync<Order>())
            .Where(o => o.UserId == userId && o.Date == date)
            .ToDictionary(o => o.VisitId, o => o);
        var attendance = (await _store.GetAllAsync<Attendance>()).FirstOrDefault(a => a.UserId == userId && a.Date == date);

        var beats = m.Beats.Values.Where(b => b.IsActive && b.AssignedUserId == userId).ToList();
        var beatIds = beats.Select(b => b.Id).ToHashSet();
        var visitedPartyIds = visits.Select(v => v.PartyId).ToHashSet();

        var view = new RouteView
        {
            UserId = user.Id,
            UserName = user.Name,
            Date = date,
            BeatNames = string.Join(", ", beats.Select(b => b.Name).OrderBy(n => n)),
            AttendanceTime = attendance?.LoginTime ?? "",
            AttendanceLat = attendance?.Lat,
            AttendanceLng = attendance?.Lng,
            Points = routePoints.Select(p => new RoutePoint
            {
                Time = p.At.ToString("HH:mm:ss", Inv),
                Kind = p.Kind,
                Lat = p.Lat,
                Lng = p.Lng,
                Accuracy = Math.Round(p.Accuracy)
            }).ToList(),
            Stops = visits.Select(v =>
            {
                orders.TryGetValue(v.Id, out var order);
                return new RouteStop
                {
                    Time = v.Time,
                    Lat = v.Lat,
                    Lng = v.Lng,
                    PartyName = m.Parties.TryGetValue(v.PartyId, out var party) ? party.Name : "",
                    IsProductive = v.IsProductive,
                    OrderNo = order?.OrderNo ?? "",
                    OrderValue = order?.TotalValue ?? 0,
                    NoOrderReason = v.NoOrderReason
                };
            }).ToList(),
            Parties = m.Parties.Values
                .Where(p => p.IsActive && (beatIds.Contains(p.BeatId) || visitedPartyIds.Contains(p.Id)))
                .OrderBy(p => p.Name)
                .Select(p => new RouteParty
                {
                    Id = p.Id,
                    Name = p.Name,
                    Address = p.Address,
                    BeatName = m.BeatName(p.BeatId),
                    Lat = p.Lat,
                    Lng = p.Lng,
                    Visited = visitedPartyIds.Contains(p.Id)
                }).ToList(),
            FirstTime = routePoints.FirstOrDefault()?.At.ToString("HH:mm", Inv) ?? "",
            LastTime = routePoints.LastOrDefault()?.At.ToString("HH:mm", Inv) ?? ""
        };

        // Distance and tracked time: skip gaps and impossible jumps (GPS glitches).
        var (km, minutes) = Measure(routePoints);
        view.DistanceKm = Math.Round((decimal)km, 1);
        view.TrackedMinutes = (int)Math.Round(minutes);
        return view;
    }

    // ------------------------------------------------------------------ Helpers

    private static bool TryParse(string[] row, out string userId, out LivePoint point)
    {
        userId = row[0];
        point = null!;
        if (string.IsNullOrEmpty(userId)) return false;
        if (!DateTime.TryParseExact(row[2], "yyyy-MM-dd HH:mm:ss", Inv, DateTimeStyles.None, out var at)) return false;
        if (!double.TryParse(row[3], NumberStyles.Float, Inv, out var lat)) return false;
        if (!double.TryParse(row[4], NumberStyles.Float, Inv, out var lng)) return false;
        double.TryParse(row[5], NumberStyles.Float, Inv, out var acc);
        point = new LivePoint(row[1], at, lat, lng, acc, row[6]);
        return true;
    }

    private static double DistanceKm(double lat1, double lng1, double lat2, double lng2)
    {
        const double r = 6371.0;
        double Rad(double d) => d * Math.PI / 180.0;
        var dLat = Rad(lat2 - lat1);
        var dLng = Rad(lng2 - lng1);
        var h = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                Math.Cos(Rad(lat1)) * Math.Cos(Rad(lat2)) * Math.Sin(dLng / 2) * Math.Sin(dLng / 2);
        return 2 * r * Math.Asin(Math.Min(1, Math.Sqrt(h)));
    }
}

/// <summary>Deletes tracking tabs (Track_ and Trip_) older than App:TrackingRetentionDays, twice a day.</summary>
public sealed class TrackingCleanupService : BackgroundService
{
    private readonly SheetStore _store;
    private readonly AppClock _clock;
    private readonly AppOptions _app;
    private readonly ILogger<TrackingCleanupService> _logger;

    public TrackingCleanupService(SheetStore store, AppClock clock, IOptions<AppOptions> app, ILogger<TrackingCleanupService> logger)
    {
        _store = store;
        _clock = clock;
        _app = app.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var cutoff = _clock.Today.AddDays(-Math.Max(7, _app.TrackingRetentionDays));
                var old = new List<string>();
                foreach (var prefix in new[] { TrackingService.TabPrefix, TrackingService.TripTabPrefix })
                {
                    old.AddRange((await _store.ListTabsAsync(prefix))
                        .Where(t => DateOnly.TryParseExact(t[prefix.Length..], "yyyy-MM-dd",
                                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && d < cutoff));
                }
                if (old.Count > 0)
                {
                    await _store.DeleteTabsAsync(old);
                    _logger.LogInformation("Deleted {Count} old tracking tab(s).", old.Count);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Tracking cleanup failed; will retry later.");
            }

            try
            {
                await Task.Delay(TimeSpan.FromHours(12), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}

[ApiController]
[Route("api/tracking")]
[Authorize]
public sealed class TrackingController : ControllerBase
{
    private readonly TrackingService _tracking;
    private readonly AppClock _clock;

    public TrackingController(TrackingService tracking, AppClock clock)
    {
        _tracking = tracking;
        _clock = clock;
    }

    /// <summary>Salesperson's or driver's phone sends a batch of GPS points (beat and/or delivery trip).</summary>
    [HttpPost("points")]
    [Authorize(Roles = Roles.SalesOrDriver)]
    public async Task<ActionResult<TrackUploadResult>> Upload([FromBody] TrackUploadRequest req) =>
        Ok(await _tracking.UploadAsync(User.UserId(), req, beatAllowed: User.Role() == Roles.Sales));

    /// <summary>Last known position of every salesperson today.</summary>
    [HttpGet("live")]
    [Authorize(Roles = Roles.Admin)]
    public async Task<ActionResult<List<LiveLocation>>> Live() => Ok(await _tracking.LiveAsync());

    /// <summary>Route, visits and beat shops of one salesperson on one day.</summary>
    [HttpGet("route")]
    [Authorize(Roles = Roles.Admin)]
    public async Task<ActionResult<RouteView>> Route([FromQuery] string userId, [FromQuery] DateOnly? date)
    {
        if (string.IsNullOrWhiteSpace(userId)) throw AppException.BadRequest("Select a salesperson.");
        var day = date ?? _clock.Today;
        if (day > _clock.Today) throw AppException.BadRequest("The date cannot be in the future.");
        return Ok(await _tracking.RouteAsync(userId, day));
    }
}