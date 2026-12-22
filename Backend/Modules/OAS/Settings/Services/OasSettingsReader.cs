using Microsoft.EntityFrameworkCore;

namespace MyApi.Modules.OAS.Settings.Services;

/// <summary>
/// Connection-level settings reader for callers that hold a raw
/// <see cref="DbContext"/> rather than the scoped
/// <see cref="IOasSettingsService"/> — i.e. the background sweeps, which
/// build one context per tenant outside any request scope.
///
/// Falls back to the built-in default whenever the row is absent or
/// <c>oas_settings</c> does not exist yet (a tenant DB that has not had
/// 008_gap_fixes.sql applied): a missing setting must never break a sweep.
/// </summary>
public static class OasSettingsReader
{
    /// <param name="db">An open context on the tenant's physical OAS database.</param>
    /// <param name="tenantId">
    /// The tenant whose setting to read. REQUIRED for any per-tenant read
    /// (e.g. the KPI shift-day start hour): a physical OAS database holds
    /// rows for MULTIPLE tenant_ids, and this raw query bypasses EF's global
    /// tenant filter, so an unscoped read returns an arbitrary tenant's value
    /// and silently corrupts every downstream figure. Pass <c>null</c> only
    /// from the DB-wide background sweeps, which run outside any request scope
    /// with no ambient tenant and deliberately read the database as a whole.
    /// </param>
    /// <param name="key">The setting key to read (see <see cref="OasSettingKeys"/>).</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<int> GetIntAsync(DbContext db, int? tenantId, string key, CancellationToken ct = default)
    {
        var fallback = int.Parse(OasSettingKeys.Defaults[key]);
        try
        {
            var values = tenantId is null
                ? await db.Database
                    .SqlQueryRaw<string>("select value from oas_settings where setting_key = {0} limit 1", key)
                    .ToListAsync(ct)
                : await db.Database
                    .SqlQueryRaw<string>("select value from oas_settings where setting_key = {0} and tenant_id = {1} limit 1", key, tenantId.Value)
                    .ToListAsync(ct);
            var raw = values.FirstOrDefault();
            if (raw is not null && OasSettingKeys.IsValid(key, raw)) return int.Parse(raw);
        }
        catch (Npgsql.PostgresException)
        {
            // table missing / not provisioned — use the default
        }
        return fallback;
    }
}
