using MyApi.Infrastructure;

namespace MyApi.Modules.Payments.Models
{
    /// <summary>
    /// Durable record that a payment-installment reminder was already issued for a
    /// given installment on a given day. Replaces the previous in-memory HashSet,
    /// which was wiped on every restart/deploy and caused the hourly reminder
    /// service to re-notify and re-email every installment due within 3 days.
    ///
    /// Tenant-scoped (ITenantEntity): the reminder service pins the context to each
    /// company via SetTenantId, so reads and the auto-stamped insert stay per-company.
    /// Keyed (TenantId, InstallmentId, ReminderDay) with a unique index as a backstop.
    /// </summary>
    public class PaymentReminderLog : ITenantEntity
    {
        public int Id { get; set; }
        public int TenantId { get; set; }
        public string InstallmentId { get; set; } = string.Empty;
        public string EntityType { get; set; } = string.Empty; // "sale" | "offer"
        public string ReminderDay { get; set; } = string.Empty; // "yyyy-MM-dd" (UTC)
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }
}
