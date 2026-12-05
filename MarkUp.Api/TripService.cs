using System.Globalization;
using MarkUp.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace MarkUp.Api;

/// <summary>
/// Delivery trips: a salesperson or a driver starts a trip on the phone for one vehicle,
/// the phone tracks the route while the app is open, billed orders can be tapped Delivered,
/// and the trip is ended on the phone. All calls are idempotent so the phone can queue them offline.
/// </summary>
public sealed class TripService
{
    /// <summary>Billed orders older than this are not offered for delivery.</summary>
    public const int DeliverableDays = 30;

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private readonly SheetStore _store;
    private readonly MasterData _masters;
    private readonly AppClock _clock;
    private readonly TrackingService _tracking;
    private readonly AppOptions _app;

    public TripService(SheetStore store, MasterData masters, AppClock clock, TrackingService tracking, IOptions<AppOptions> app)
    {
        _store = store;
        _masters = masters;
        _clock = clock;
        _tracking = tracking;
        _app = app.Value;
    }

    private static bool IsInvolved(Trip t, string userId) =>
        t.StartedByUserId == userId || t.DriverUserId == userId || t.SalesUserId == userId;

    // ------------------------------------------------------------------ Bootstrap (phone)

    public async Task<TripBootstrap> BootstrapAsync(string userId)
    {
        var m = await _masters.LoadAsync();
        var trips = await _store.GetAllAsync<Trip>();
        var vehicles = await _store.GetAllAsync<Vehicle>();
        var orders = await _store.GetAllAsync<Order>();
        var vehicleById = vehicles.ToDictionary(v => v.Id);

        var running = trips.Where(t => t.Status == TripStatus.Active).ToList();
        var mine = running.Where(t => IsInvolved(t, userId)).OrderByDescending(t => t.Date).ThenByDescending(t => t.StartTime).FirstOrDefault();

        var boot = new TripBootstrap
        {
            Today = _clock.Today,
            ActiveTrip = mine == null ? null : ToView(mine, m, vehicleById, orders),
            Vehicles = vehicles.Where(v => v.IsActive).OrderBy(v => v.Number).Select(v =>
            {
                var busy = running.FirstOrDefault(t => t.VehicleId == v.Id);
                return new TripVehicle
                {
                    Id = v.Id,
                    Number = v.Number,
                    Name = v.Name,
                    Type = v.Type,
                    BusyWith = busy == null ? "" : m.UserName(busy.StartedByUserId)
                };
            }).ToList(),
            Drivers = m.Users.Values.Where(u => u.IsActive && u.Role == Roles.Driver).OrderBy(u => u.Name)
                .Select(u => new LookupItem { Id = u.Id, Name = u.Name }).ToList(),
            Salespeople = m.Users.Values.Where(u => u.IsActive && u.Role == Roles.Sales).OrderBy(u => u.Name)
                .Select(u => new LookupItem { Id = u.Id, Name = u.Name }).ToList()
        };

        var since = _clock.Today.AddDays(-DeliverableDays);
        boot.Orders = orders
            .Where(o => o.Status == OrderStatus.Billed)
            .Where(o => (string.IsNullOrEmpty(o.DeliveredAt) && o.Date >= since)
                        || (mine != null && o.DeliveryTripId == mine.Id))
            .Select(o =>
            {
                m.Parties.TryGetValue(o.PartyId, out var p);
                return new DeliverableOrder
                {
                    Id = o.Id,
                    OrderNo = o.OrderNo,
                    Date = o.Date,
                    PartyId = o.PartyId,
                    PartyName = p?.Name ?? "",
                    PartyAddress = p?.Address ?? "",
                    PartyPhone = p?.Phone ?? "",
                    BeatName = m.BeatName(o.BeatId),
                    PartyLat = p?.Lat,
                    PartyLng = p?.Lng,
                    TotalValue = o.TotalValue,
                    DeliveredAt = o.DeliveredAt,
                    Delivered = !string.IsNullOrEmpty(o.DeliveredAt)
                };
            })
            .OrderBy(o => o.Delivered)
            .ThenBy(o => o.BeatName)
            .ThenBy(o => o.PartyName)
            .ThenBy(o => o.Date)
            .ToList();
        return boot;
    }

    // ------------------------------------------------------------------ Start / end

    public async Task<TripView> StartAsync(string userId, string role, StartTripRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Id)) throw AppException.BadRequest("Missing trip id.");
        ValidateLocation(req.Lat, req.Lng, "start the trip");
        var at = ResolveCapturedAt(req.CapturedAt);
        var m = await _masters.LoadAsync();

        var trip = await _store.WriteLockedAsync(async () =>
        {
            var trips = await _store.GetAllAsync<Trip>();
            var existing = trips.FirstOrDefault(t => t.Id == req.Id.Trim());
            if (existing != null)
            {
                if (!IsInvolved(existing, userId)) throw AppException.Conflict("Trip id already used.");
                return existing; // sent again by the phone
            }

            var vehicle = await _store.FindAsync<Vehicle>(req.VehicleId);
            if (vehicle == null || !vehicle.IsActive) throw AppException.BadRequest("Select an active vehicle.");

            string driverId, salesId;
            if (role == Roles.Driver)
            {
                driverId = userId;
                salesId = (req.SalesUserId ?? "").Trim();
                if (salesId.Length > 0 && !(m.Users.TryGetValue(salesId, out var s) && s.IsActive && s.Role == Roles.Sales))
                    throw AppException.BadRequest("Select a valid salesperson.");
            }
            else
            {
                salesId = userId;
                driverId = (req.DriverUserId ?? "").Trim();
                if (driverId.Length > 0 && !(m.Users.TryGetValue(driverId, out var d) && d.IsActive && d.Role == Roles.Driver))
                    throw AppException.BadRequest("Select a valid driver.");
            }

            var running = trips.Where(t => t.Status == TripStatus.Active).ToList();
            var vehicleBusy = running.FirstOrDefault(t => t.VehicleId == vehicle.Id);
            if (vehicleBusy != null)
                throw AppException.Conflict($"{vehicle.Number} is already on a trip started by {m.UserName(vehicleBusy.StartedByUserId)}. End that trip first.");
            foreach (var person in new[] { userId, driverId, salesId }.Where(x => x.Length > 0).Distinct())
            {
                if (running.Any(t => IsInvolved(t, person)))
                    throw AppException.Conflict(person == userId
                        ? "You already have a trip running. End it before starting a new one."
                        : $"{m.UserName(person)} is already on another running trip.");
            }

            var row = new Trip
            {
                Id = req.Id.Trim(),
                VehicleId = vehicle.Id,
                Date = DateOnly.FromDateTime(at),
                Status = TripStatus.Active,
                StartedByUserId = userId,
                DriverUserId = driverId,
                SalesUserId = salesId,
                StartTime = AppClock.TimeText(at),
                StartLat = req.Lat,
                StartLng = req.Lng,
                SyncedAt = _clock.Now
            };
            await _store.AddAsync(row);
            return row;
        });

        return await ViewAsync(trip);
    }

    /// <summary>Ends a trip. Anyone on the trip can end it; Admin can end any running trip (e.g. forgotten ones).</summary>
    public async Task<TripView> EndAsync(string userId, bool isAdmin, string tripId, EndTripRequest req)
    {
        var at = isAdmin && req.CapturedAt == default ? _clock.Now : ResolveCapturedAt(req.CapturedAt);
        var hasGps = req.Lat is >= -90 and <= 90 && req.Lng is >= -180 and <= 180 && !(req.Lat == 0 && req.Lng == 0);

        var trip = await _store.WriteLockedAsync(async () =>
        {
            var t = await _store.FindAsync<Trip>(tripId) ?? throw AppException.NotFound("Trip not found.");
            if (!isAdmin && !IsInvolved(t, userId)) throw AppException.Forbidden("This is not your trip.");
            if (t.Status == TripStatus.Completed) return t; // sent again by the phone

            var start = t.Date.ToDateTime(TimeOnly.ParseExact(t.StartTime, "HH:mm", Inv));
            if (at < start) at = start;

            t.Status = TripStatus.Completed;
            t.EndDate = DateOnly.FromDateTime(at).ToString("yyyy-MM-dd", Inv);
            t.EndTime = AppClock.TimeText(at);
            t.EndLat = hasGps ? req.Lat : 0;
            t.EndLng = hasGps ? req.Lng : 0;
            t.EndedByUserId = userId;
            t.Note = (req.Note ?? "").Trim();
            t.SyncedAt = _clock.Now;
            await _store.UpdateAsync(t);
            return t;
        });

        // Distance from the stored route (outside the lock: it reads the Trip_ tabs).
        try
        {
            var km = await _tracking.TripDistanceKmAsync(trip);
            if (km != trip.DistanceKm)
            {
                await _store.WriteLockedAsync(async () =>
                {
                    var t = await _store.FindAsync<Trip>(trip.Id);
                    if (t == null) return;
                    t.DistanceKm = km;
                    await _store.UpdateAsync(t);
                    trip = t;
                });
            }
        }
        catch (Exception)
        {
            // Distance is a nice-to-have; the trip is already ended.
        }

        return await ViewAsync(trip);
    }

    // ------------------------------------------------------------------ Delivered tap

    public async Task<DeliveryResult> DeliverAsync(string userId, string tripId, DeliveryRequest req)
    {
        var at = ResolveCapturedAt(req.CapturedAt);
        var hasGps = req.Lat is >= -90 and <= 90 && req.Lng is >= -180 and <= 180 && !(req.Lat == 0 && req.Lng == 0);

        return await _store.WriteLockedAsync(async () =>
        {
            var trip = await _store.FindAsync<Trip>(tripId) ?? throw AppException.NotFound("Trip not found.");
            if (!IsInvolved(trip, userId)) throw AppException.Forbidden("This is not your trip.");

            var order = await _store.FindAsync<Order>(req.OrderId) ?? throw AppException.NotFound("Order not found.");
            if (!string.IsNullOrEmpty(order.DeliveredAt))
                return new DeliveryResult { OrderId = order.Id, OrderNo = order.OrderNo, DeliveredAt = order.DeliveredAt, AlreadyDelivered = true };
            if (order.Status != OrderStatus.Billed)
                throw AppException.BadRequest(order.Status == OrderStatus.Cancelled
                    ? $"Order {order.OrderNo} was cancelled."
                    : $"Order {order.OrderNo} is not billed yet.");

            order.DeliveredAt = at.ToString("yyyy-MM-dd HH:mm", Inv);
            order.DeliveredBy = userId;
            order.DeliveryTripId = trip.Id;
            order.DeliveryLat = hasGps ? req.Lat : 0;
            order.DeliveryLng = hasGps ? req.Lng : 0;
            await _store.UpdateAsync(order);
            return new DeliveryResult { OrderId = order.Id, OrderNo = order.OrderNo, DeliveredAt = order.DeliveredAt };
        });
    }

    /// <summary>Undo a wrong tap. Only on the same trip, while it is still running.</summary>
    public async Task UndoDeliveryAsync(string userId, string tripId, string orderId)
    {
        await _store.WriteLockedAsync(async () =>
        {
            var trip = await _store.FindAsync<Trip>(tripId) ?? throw AppException.NotFound("Trip not found.");
            if (!IsInvolved(trip, userId)) throw AppException.Forbidden("This is not your trip.");
            if (trip.Status != TripStatus.Active) throw AppException.BadRequest("The trip has ended; a delivery can no longer be undone.");

            var order = await _store.FindAsync<Order>(orderId) ?? throw AppException.NotFound("Order not found.");
            if (order.DeliveryTripId != trip.Id) return; // not delivered on this trip: nothing to undo

            order.DeliveredAt = "";
            order.DeliveredBy = "";
            order.DeliveryTripId = "";
            order.DeliveryLat = 0;
            order.DeliveryLng = 0;
            await _store.UpdateAsync(order);
        });
    }

    // ------------------------------------------------------------------ Admin list

    /// <summary>Trips started on the day, plus any still running (newest first).</summary>
    public async Task<List<TripView>> ListAsync(DateOnly date)
    {
        var m = await _masters.LoadAsync();
        var vehicles = (await _store.GetAllAsync<Vehicle>()).ToDictionary(v => v.Id);
        var orders = await _store.GetAllAsync<Order>();
        return (await _store.GetAllAsync<Trip>())
            .Where(t => t.Date == date || t.Status == TripStatus.Active)
            .OrderByDescending(t => t.Status == TripStatus.Active)
            .ThenByDescending(t => t.Date)
            .ThenByDescending(t => t.StartTime)
            .Select(t => ToView(t, m, vehicles, orders))
            .ToList();
    }

    // ------------------------------------------------------------------ Helpers

    public async Task<TripView> ViewAsync(Trip trip)
    {
        var m = await _masters.LoadAsync();
        var vehicles = (await _store.GetAllAsync<Vehicle>()).ToDictionary(v => v.Id);
        var orders = await _store.GetAllAsync<Order>();
        return ToView(trip, m, vehicles, orders);
    }

    public static TripView ToView(Trip t, MasterSnapshot m, IReadOnlyDictionary<string, Vehicle> vehicles, IEnumerable<Order> orders)
    {
        vehicles.TryGetValue(t.VehicleId, out var v);
        return new TripView
        {
            Id = t.Id,
            Date = t.Date,
            Status = t.Status,
            VehicleId = t.VehicleId,
            VehicleNumber = v?.Number ?? "",
            VehicleName = v?.Name ?? "",
            DriverUserId = t.DriverUserId,
            DriverName = m.UserName(t.DriverUserId),
            SalesUserId = t.SalesUserId,
            SalesName = m.UserName(t.SalesUserId),
            StartedByName = m.UserName(t.StartedByUserId),
            StartTime = t.StartTime,
            EndDate = t.EndDate,
            EndTime = t.EndTime,
            DistanceKm = t.DistanceKm,
            DeliveredCount = orders.Count(o => o.DeliveryTripId == t.Id),
            Note = t.Note
        };
    }

    private DateTime ResolveCapturedAt(DateTime capturedAt)
    {
        var now = _clock.Now;
        if (capturedAt == default) return now;
        if (capturedAt > now.AddMinutes(10))
            throw AppException.BadRequest("The phone's date/time is ahead of the real time. Fix the phone clock and try again.");
        if (capturedAt < now.AddDays(-Math.Max(1, _app.MaxOfflineDays)))
            throw AppException.BadRequest($"This record is older than {_app.MaxOfflineDays} days and cannot be synced.");
        return capturedAt;
    }

    private static void ValidateLocation(double lat, double lng, string action)
    {
        if (double.IsNaN(lat) || double.IsNaN(lng) || lat < -90 || lat > 90 || lng < -180 || lng > 180 || (lat == 0 && lng == 0))
            throw AppException.BadRequest($"Your location is needed to {action}. Turn on location (GPS) and try again.");
    }
}

[ApiController]
[Route("api/trips")]
[Authorize]
public sealed class TripsController : ControllerBase
{
    private readonly TripService _trips;
    private readonly TrackingService _tracking;
    private readonly AppClock _clock;

    public TripsController(TripService trips, TrackingService tracking, AppClock clock)
    {
        _trips = trips;
        _tracking = tracking;
        _clock = clock;
    }

    /// <summary>GET /api/trips?date=yyyy-MM-dd (Admin): trips started that day, plus any still running.</summary>
    [HttpGet]
    [Authorize(Roles = Roles.Admin)]
    public async Task<ActionResult<List<TripView>>> List([FromQuery] string? date)
    {
        var day = _clock.Today;
        if (!string.IsNullOrWhiteSpace(date) &&
            !DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day))
            throw AppException.BadRequest("Date must be in yyyy-MM-dd format.");
        return Ok(await _trips.ListAsync(day));
    }

    /// <summary>Vehicles on running trips with their last position (Admin live map).</summary>
    [HttpGet("live")]
    [Authorize(Roles = Roles.Admin)]
    public async Task<ActionResult<List<LiveVehicle>>> Live() => Ok(await _tracking.LiveVehiclesAsync());

    /// <summary>Route and deliveries of one trip (Admin map).</summary>
    [HttpGet("{id}/route")]
    [Authorize(Roles = Roles.Admin)]
    public async Task<ActionResult<TripRouteView>> Route(string id) => Ok(await _tracking.TripRouteAsync(id));

    /// <summary>Vehicles, drivers, salespeople, running trip and orders to deliver.</summary>
    [HttpGet("bootstrap")]
    [Authorize(Roles = Roles.SalesOrDriver)]
    public async Task<ActionResult<TripBootstrap>> Bootstrap() => Ok(await _trips.BootstrapAsync(User.UserId()));

    [HttpPost]
    [Authorize(Roles = Roles.SalesOrDriver)]
    public async Task<ActionResult<TripView>> Start([FromBody] StartTripRequest req) =>
        Ok(await _trips.StartAsync(User.UserId(), User.Role(), req));

    /// <summary>Phone (Sales/Driver on the trip) or Admin ends a trip.</summary>
    [HttpPost("{id}/end")]
    [Authorize(Roles = Roles.SalesOrDriver + "," + Roles.Admin)]
    public async Task<ActionResult<TripView>> End(string id, [FromBody] EndTripRequest req) =>
        Ok(await _trips.EndAsync(User.UserId(), User.Role() == Roles.Admin, id, req));

    [HttpPost("{id}/deliveries")]
    [Authorize(Roles = Roles.SalesOrDriver)]
    public async Task<ActionResult<DeliveryResult>> Deliver(string id, [FromBody] DeliveryRequest req) =>
        Ok(await _trips.DeliverAsync(User.UserId(), id, req));

    [HttpDelete("{id}/deliveries/{orderId}")]
    [Authorize(Roles = Roles.SalesOrDriver)]
    public async Task<IActionResult> UndoDelivery(string id, string orderId)
    {
        await _trips.UndoDeliveryAsync(User.UserId(), id, orderId);
        return NoContent();
    }
}