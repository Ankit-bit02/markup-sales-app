using MarkUp.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MarkUp.Api;

public sealed class BillingService
{
    private readonly SheetStore _store;
    private readonly MasterData _masters;
    private readonly AppClock _clock;

    public BillingService(SheetStore store, MasterData masters, AppClock clock)
    {
        _store = store;
        _masters = masters;
        _clock = clock;
    }

    /// <summary>Today's Order panel: every order placed today, any status.</summary>
    public Task<List<OrderView>> TodayAsync()
    {
        var today = _clock.Today;
        return LoadAsync(o => o.Date == today);
    }

    /// <summary>Old Pending Orders panel: earlier orders not yet billed (includes cancelled ones).</summary>
    public Task<List<OrderView>> PendingAsync()
    {
        var today = _clock.Today;
        return LoadAsync(o => o.Date < today && o.Status != OrderStatus.Billed);
    }

    private async Task<List<OrderView>> LoadAsync(Func<Order, bool> filter)
    {
        var m = await _masters.LoadAsync();
        var orders = (await _store.GetAllAsync<Order>()).Where(filter).ToList();
        var ids = orders.Select(o => o.Id).ToHashSet();
        var items = (await _store.GetAllAsync<OrderItem>()).Where(i => ids.Contains(i.OrderId)).ToLookup(i => i.OrderId);

        return orders
            .OrderByDescending(o => o.Date).ThenByDescending(o => o.Time).ThenByDescending(o => o.OrderNo)
            .Select(o => ToView(o, items[o.Id], m))
            .ToList();
    }

    public static OrderView ToView(Order o, IEnumerable<OrderItem> items, MasterSnapshot m)
    {
        m.Parties.TryGetValue(o.PartyId, out var party);
        return new OrderView
        {
            Id = o.Id,
            OrderNo = o.OrderNo,
            Date = o.Date,
            Time = o.Time,
            Status = o.Status,
            PartyName = party?.Name ?? "",
            PartyAddress = party?.Address ?? "",
            PartyContactPerson = party?.ContactPerson ?? "",
            PartyPhone = party?.Phone ?? "",
            SalesPersonName = m.UserName(o.UserId),
            BeatName = m.BeatName(o.BeatId),
            DealerName = m.DealerName(o.DealerId),
            TotalValue = o.TotalValue,
            OrderedValue = o.OrderedValue > 0 ? o.OrderedValue : o.TotalValue,
            BillEdited = o.BillEdited,
            BillNote = o.BillNote,
            CancelReason = o.CancelReason,
            BilledByName = m.UserName(o.BilledBy),
            BilledAt = o.BilledAt,
            CancelledByName = m.UserName(o.CancelledBy),
            CancelledAt = o.CancelledAt,
            Lat = o.Lat,
            Lng = o.Lng,
            LocationName = o.LocationName,
            Items = items.Select(i =>
            {
                m.Products.TryGetValue(i.ProductId, out var p);
                m.Schemes.TryGetValue(i.SchemeId, out var sc);
                var wasEdited = i.OrderedQty > 0;
                return new OrderItemView
                {
                    ItemId = i.Id,
                    ProductCode = p?.Code ?? "",
                    ProductName = p?.Name ?? i.ProductId,
                    Qty = i.Qty,
                    UnitName = m.UnitName(p, i.Unit),
                    Rate = i.Rate,
                    Discount = i.Discount,
                    FreeQty = i.FreeQty,
                    LineValue = i.LineValue,
                    SchemeName = m.SchemeName(i.SchemeId),
                    OrderedQty = wasEdited ? i.OrderedQty : i.Qty,
                    OrderedFreeQty = wasEdited ? i.OrderedFreeQty : i.FreeQty,
                    OrderedLineValue = wasEdited ? i.OrderedLineValue : i.LineValue,
                    Unit = i.Unit,
                    ConvFactor = i.Qty > 0 && i.BaseQty > 0 ? i.BaseQty / i.Qty : (p?.ConvFactor > 0 ? p.ConvFactor : 1),
                    SchemeId = i.SchemeId,
                    SchemeType = sc?.Type ?? "",
                    SchemeValue = sc?.Value ?? 0,
                    SchemeMinQty = sc?.MinQty ?? 0
                };
            }).ToList()
        };
    }

    /// <summary>
    /// Bill done. Billing staff may lower quantities (down to 0 = not supplied) when stock is short.
    /// Changed lines are re-priced at the ordered rate with the same scheme rules; the order's value becomes the billed value
    /// (targets, achievement and reports use it), and the ordered figures are kept for reference.
    /// </summary>
    public async Task<OrderView> MarkBilledAsync(string orderId, string byUserId, BillOrderRequest req)
    {
        var m = await _masters.LoadAsync();
        var wanted = new Dictionary<string, decimal>();
        foreach (var l in req.Lines ?? new List<BillLineRequest>())
        {
            if (string.IsNullOrWhiteSpace(l.ItemId)) continue;
            wanted[l.ItemId.Trim()] = Math.Round(l.Qty, 3);
        }
        var note = (req.Note ?? "").Trim();

        await _store.WriteLockedAsync(async () =>
        {
            var order = await _store.FindAsync<Order>(orderId) ?? throw AppException.NotFound("Order not found.");
            if (order.Status == OrderStatus.Billed) throw AppException.Conflict($"Order {order.OrderNo} is already billed.");

            var items = (await _store.GetAllAsync<OrderItem>()).Where(i => i.OrderId == order.Id).ToList();
            var unknown = wanted.Keys.FirstOrDefault(k => items.All(i => i.Id != k));
            if (unknown != null) throw AppException.BadRequest("The order changed. Refresh and try again.");

            var changed = false;
            foreach (var item in items)
            {
                var qty = wanted.TryGetValue(item.Id, out var w) ? w : item.Qty;
                m.Products.TryGetValue(item.ProductId, out var product);
                var name = product?.Name ?? "a product";
                if (qty < 0) throw AppException.BadRequest($"Quantity for {name} cannot be below 0.");
                if (qty > item.Qty)
                    throw AppException.BadRequest($"{name}: cannot bill more than ordered ({item.Qty.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}).");

                // Keep what was ordered.
                item.OrderedQty = item.Qty;
                item.OrderedFreeQty = item.FreeQty;
                item.OrderedLineValue = item.LineValue;
                if (qty == item.Qty) continue;

                changed = true;
                Reprice(item, qty, product, m, order.Date);
            }

            if (items.Count > 0 && items.All(i => i.Qty == 0))
                throw AppException.BadRequest("All quantities are 0. Cancel the order instead.");
            if (changed && note.Length < 3)
                throw AppException.BadRequest("Enter the reason for changing quantities (e.g. short stock).");

            order.OrderedValue = order.TotalValue;
            if (items.Count > 0) order.TotalValue = items.Sum(i => i.LineValue);
            order.BillEdited = changed;
            order.BillNote = note;
            order.Status = OrderStatus.Billed;
            order.BilledBy = byUserId;
            order.BilledAt = AppClock.StampText(_clock.Now);

            await _store.UpdateRangeAsync(items);
            await _store.UpdateAsync(order);
        });
        return await GetAsync(orderId);
    }

    /// <summary>Prices a line again for the billed quantity: same rate as ordered, same unit, same scheme rules.</summary>
    private static void Reprice(OrderItem item, decimal qty, Product? product, MasterSnapshot m, DateOnly orderDate)
    {
        if (qty == 0)
        {
            item.Qty = 0;
            item.BaseQty = 0;
            item.Gross = 0;
            item.Discount = 0;
            item.FreeQty = 0;
            item.LineValue = 0;
            return;
        }

        // Conversion as used when ordered (base qty / qty), so a later product edit does not change the bill.
        var conv = item.Qty > 0 && item.BaseQty > 0 ? item.BaseQty / item.Qty : (product?.ConvFactor > 0 ? product.ConvFactor : 1);
        var priceAs = new Product { Id = item.ProductId, ConvFactor = item.Unit == UnitKinds.Second ? conv : 1, RetailerRate = item.Rate };

        // The scheme was valid when the order was taken; only its minimum quantity is checked again.
        Scheme? scheme = null;
        if (!string.IsNullOrEmpty(item.SchemeId) && m.Schemes.TryGetValue(item.SchemeId, out var s))
        {
            scheme = new Scheme
            {
                Id = s.Id,
                ProductId = item.ProductId,
                Type = s.Type,
                Value = s.Value,
                MinQty = s.MinQty,
                StartDate = DateOnly.MinValue,
                EndDate = DateOnly.MaxValue,
                IsActive = true
            };
        }

        var calc = Pricing.Calculate(priceAs, qty, item.Unit, scheme, orderDate);
        item.Qty = qty;
        item.BaseQty = calc.BaseQty;
        item.Gross = calc.Gross;
        item.Discount = calc.Discount;
        item.FreeQty = calc.FreeQty;
        item.LineValue = calc.LineValue;
        if (!calc.SchemeApplied) item.SchemeId = ""; // below the scheme's minimum quantity now
    }

    public async Task<OrderView> CancelAsync(string orderId, string byUserId, string reason)
    {
        reason = (reason ?? "").Trim();
        if (reason.Length < 3 || reason.Length > 200) throw AppException.BadRequest("Reason must be 3 to 200 characters.");

        await _store.WriteLockedAsync(async () =>
        {
            var order = await _store.FindAsync<Order>(orderId) ?? throw AppException.NotFound("Order not found.");
            if (order.Status == OrderStatus.Billed)
                throw AppException.Conflict($"Order {order.OrderNo} is already billed and cannot be cancelled.");

            order.Status = OrderStatus.Cancelled;
            order.CancelReason = reason;
            order.CancelledBy = byUserId;
            order.CancelledAt = AppClock.StampText(_clock.Now);
            await _store.UpdateAsync(order);
        });
        return await GetAsync(orderId);
    }

    public async Task<OrderView> GetAsync(string orderId)
    {
        var m = await _masters.LoadAsync();
        var order = await _store.FindAsync<Order>(orderId) ?? throw AppException.NotFound("Order not found.");
        var items = (await _store.GetAllAsync<OrderItem>()).Where(i => i.OrderId == orderId);
        return ToView(order, items, m);
    }
}

[ApiController]
[Route("api/billing")]
[Authorize(Roles = Roles.AdminOrBill)]
public sealed class BillingController : ControllerBase
{
    private readonly BillingService _billing;

    public BillingController(BillingService billing) => _billing = billing;

    [HttpGet("today")]
    public async Task<ActionResult<List<OrderView>>> Today() => Ok(await _billing.TodayAsync());

    [HttpGet("pending")]
    public async Task<ActionResult<List<OrderView>>> Pending() => Ok(await _billing.PendingAsync());

    /// <summary>Bill done, optionally with lowered quantities (send the changed lines and a note).</summary>
    [HttpPost("{id}/bill")]
    public async Task<ActionResult<OrderView>> Bill(string id, [FromBody] BillOrderRequest req) =>
        Ok(await _billing.MarkBilledAsync(id, User.UserId(), req));

    [HttpPost("{id}/cancel")]
    public async Task<ActionResult<OrderView>> Cancel(string id, [FromBody] CancelOrderRequest req) =>
        Ok(await _billing.CancelAsync(id, User.UserId(), req.Reason));
}