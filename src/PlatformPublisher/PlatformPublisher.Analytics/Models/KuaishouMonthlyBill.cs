namespace PlatformPublisher.Analytics.Models;

public sealed record KuaishouMonthlyBill(
    DateOnly Month, string SupplierId, string SupplierName, decimal? Amount, string Status, DateTimeOffset CollectedAt);
