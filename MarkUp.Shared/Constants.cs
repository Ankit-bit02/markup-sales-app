namespace MarkUp.Shared;

public static class Roles
{
    public const string Admin = "Admin";
    public const string Sales = "Sales";
    public const string Bill = "Bill";

    /// <summary>Drives the delivery vehicle. Sees only the Delivery Trip screen.</summary>
    public const string Driver = "Driver";

    public const string AdminOrBill = Admin + "," + Bill;
    public const string SalesOrDriver = Sales + "," + Driver;

    public static readonly string[] All = { Admin, Sales, Bill, Driver };

    public static bool IsValid(string? role) => role is Admin or Sales or Bill or Driver;
}

public static class TripStatus
{
    public const string Active = "Active";
    public const string Completed = "Completed";
}

public static class OrderStatus
{
    public const string Pending = "Pending";
    public const string Billed = "Billed";
    public const string Cancelled = "Cancelled";
}

public static class SchemeTypes
{
    public const string Percent = "Percent";
    public const string Flat = "Flat";
    public const string FreeQty = "FreeQty";

    public static readonly string[] All = { Percent, Flat, FreeQty };

    public static bool IsValid(string? type) => type is Percent or Flat or FreeQty;

    public static string Label(string? type) => type switch
    {
        Percent => "Percent discount",
        Flat => "Flat discount",
        FreeQty => "Free quantity",
        _ => type ?? ""
    };
}

public static class UnitKinds
{
    /// <summary>Base unit of the product (e.g. pcs). Rates are per base unit.</summary>
    public const string Unit = "Unit";

    /// <summary>Second (larger) unit of the product (e.g. box = ConvFactor base units).</summary>
    public const string Second = "Second";

    public static bool IsValid(string? unit) => unit is Unit or Second;
}

public static class ReportKinds
{
    public const string PartyList = "party-list";
    public const string Dsr = "dsr";
    public const string Products = "products";
    public const string TargetVsAch = "target-vs-ach";
    public const string ProductTarget = "product-target";
    public const string Attendance = "attendance";
    public const string Trips = "trips";
}

public static class TargetViews
{
    public const string Daily = "daily";
    public const string Mtd = "mtd";
    public const string Monthly = "monthly";
    public const string Overall = "overall";
}

public static class ProfileOptions
{
    public static readonly string[] Sexes = { "Male", "Female", "Other" };
    public static readonly string[] MaritalStatuses = { "Single", "Married", "Divorced" };

    public const int MaxPhotoChars = 45000;
}


/// <summary>Distance and "is the salesperson at the shop" rule, shared by the phone and the server.</summary>
public static class Geo
{
    public static double DistanceM(double lat1, double lng1, double lat2, double lng2)
    {
        const double r = 6371000.0;
        static double Rad(double d) => d * Math.PI / 180.0;
        var dLat = Rad(lat2 - lat1);
        var dLng = Rad(lng2 - lng1);
        var h = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                Math.Cos(Rad(lat1)) * Math.Cos(Rad(lat2)) * Math.Sin(dLng / 2) * Math.Sin(dLng / 2);
        return 2 * r * Math.Asin(Math.Min(1, Math.Sqrt(h)));
    }

    /// <summary>
    /// Null when the visit may be saved; otherwise the message to show.
    /// radiusM = 0 switches the check off. Accuracy 0 means "unknown" (older app versions).
    /// A shop without GPS passes: its first visit saves the location.
    /// </summary>
    public static string? CheckAtShop(double lat, double lng, double accuracy, double? shopLat, double? shopLng,
                                      string shopName, int radiusM, int maxAccuracyM)
    {
        if (radiusM <= 0) return null;
        if (accuracy > maxAccuracyM)
            return $"Your GPS is not accurate enough (about {accuracy:0} m; {maxAccuracyM} m or better is needed). " +
                   "Step outside near the shop, wait a few seconds and try again.";
        if (shopLat is not { } sLat || shopLng is not { } sLng) return null;
        var d = DistanceM(lat, lng, sLat, sLng);
        return d > radiusM
            ? $"You are {d:0} m from {shopName}. Visits can only be saved within {radiusM} m of the shop. Go to the shop and try again."
            : null;
    }
}


/// <summary>Week days a beat is visited (stored as "Sunday,Thursday"; empty = any day).</summary>
public static class BeatDays
{
    /// <summary>Nepal week order: Sunday first.</summary>
    public static readonly DayOfWeek[] Week =
    {
        DayOfWeek.Sunday, DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday,
        DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday
    };

    public static List<DayOfWeek> Parse(string? text)
    {
        var set = new HashSet<DayOfWeek>();
        foreach (var part in (text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Enum.TryParse<DayOfWeek>(part, true, out var d) && Enum.IsDefined(d)) set.Add(d);
        }
        return Week.Where(set.Contains).ToList();
    }

    /// <summary>Canonical text in week order, e.g. "Sunday,Thursday".</summary>
    public static string Format(IEnumerable<DayOfWeek> days) =>
        string.Join(",", Week.Where(days.Contains).Select(d => d.ToString()));

    /// <summary>True when the beat is visited on this day (a beat with no days set is visited any day).</summary>
    public static bool IsOn(string? text, DayOfWeek day)
    {
        var days = Parse(text);
        return days.Count == 0 || days.Contains(day);
    }

    public static string Short(DayOfWeek d) => d.ToString()[..3];

    /// <summary>"Sun, Thu", or "Every day" when none is set.</summary>
    public static string Label(string? text)
    {
        var days = Parse(text);
        return days.Count == 0 ? "Every day" : string.Join(", ", days.Select(Short));
    }
}