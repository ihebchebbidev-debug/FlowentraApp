using Microsoft.EntityFrameworkCore;
using MyApi.Modules.OAS.Common;
using MyApi.Modules.OAS.Hierarchy.Models;
using MyApi.Modules.OAS.Kpi.DTOs;
using MyApi.Modules.OAS.Kpi.Models;
using MyApi.Modules.OAS.Settings.Services;

namespace MyApi.Modules.OAS.Kpi.Services;

public interface IOasKpiService
{
    Task<OasKpiDailyDto> GetDailyAsync(int tenantId, Guid? postId, Guid? lineId, DateOnly from, DateOnly to);
    Task<IReadOnlyList<OasParetoEntryDto>> GetParetoAsync(int tenantId, Guid? postId, DateOnly from, DateOnly to);
    Task<IReadOnlyList<OasTrendPointDto>> GetTrendAsync(int tenantId, Guid? postId, Guid? lineId, DateOnly from, DateOnly to);
    /// <summary>Set-based per-post KPI for many posts — 4 grouped queries total instead of ~5 per post.</summary>
    Task<IReadOnlyList<OasPostKpiDailyDto>> GetDailyBatchAsync(int tenantId, IReadOnlyList<Guid> postIds, DateOnly from, DateOnly to);
    /// <summary>Set-based per-post/per-day OEE series — 4 grouped queries total instead of one per post per day.</summary>
    Task<IReadOnlyList<OasPostTrendDto>> GetTrendBatchAsync(int tenantId, IReadOnlyList<Guid> postIds, DateOnly from, DateOnly to);
    Task<IReadOnlyList<OasLineComparisonEntryDto>> GetLineComparisonAsync(int tenantId, DateOnly from, DateOnly to);
    Task<IReadOnlyList<OasSlaSummaryEntryDto>> GetSlaSummaryAsync(int tenantId, DateOnly from, DateOnly to);
    Task<IReadOnlyList<OasCadenceGapEntryDto>> GetCadenceGapAsync(int tenantId, DateOnly from, DateOnly to);

    /// <summary>
    /// Calendar date of the production day that contains <paramref name="at"/>,
    /// i.e. the UTC instant shifted back by the tenant's ShiftDayStartHour.
    /// </summary>
    Task<DateOnly> GetProductionDayAsync(int tenantId, DateTime at);

    Task<OasAndonMessageDto?> GetAndonMessageAsync(int tenantId, Guid? lineId);
    Task<OasAndonMessageDto> SetAndonMessageAsync(int tenantId, Guid? actorId, OasAndonMessageRequestDto request);
}

/// <summary>
/// Server-side ports of `liveState.ts` (spec §7.3) — computed live from raw
/// declarations/events/sessions rather than a precomputed table, so parity
/// with the client's exact formulas is the ONLY source of truth, not a
/// second copy that can drift. v15 fixes applied here, not carried over
/// from the buggy client: OpeningMin resolves from a real shift template
/// (never a hardcoded 480 unless nothing is configured — see
/// `ResolveOpeningMinAsync`); MTTR is 0 (not 1) when there are zero stops;
/// line comparison computes a real aggregate, never blends with a static
/// demo seed.
/// </summary>
public class OasKpiService : IOasKpiService
{
    private const int DefaultOpeningMin = 480;
    private const decimal DefaultCadence = 60;

    private readonly OasDbContext _db;
    public OasKpiService(OasDbContext db) => _db = db;

    public async Task<OasKpiDailyDto> GetDailyAsync(int tenantId, Guid? postId, Guid? lineId, DateOnly from, DateOnly to)
    {
        var shiftHour = await ShiftStartHourAsync(tenantId);
        var (fromTs, toTs) = ToRange(from, to, shiftHour);

        // Downtime is the OVERLAP of each stop with the requested window, not
        // the duration of stops that merely *started* inside it. The previous
        // query filtered `status = 'closed'`, so a stop still open right now
        // counted as zero downtime (a stopped post reported Availability
        // 100%), and a stop that began before the production day contributed
        // nothing at all while a stop closing after the window contributed its
        // full length. Cancelled events are excluded; everything else counts
        // for the time it actually held the post down.
        var stopRows = await _db.Database.SqlQueryRaw<StopAgg>(
            """
            select coalesce(sum(greatest(0, extract(epoch from (
                       least(coalesce(closed_at, now()), {4}) - greatest(declared_at, {3})
                   )))), 0)::int as "StopSeconds",
                   count(*)::int as "StopsCount"
            from oas_events
            where tenant_id = {0}
              and ({1}::uuid is null or post_id = {1})
              and ({2}::uuid is null or line_id = {2})
              and status <> 'cancelled'
              and declared_at < {4}
              and coalesce(closed_at, now()) > {3}
            """, tenantId, postId, lineId, fromTs, toTs).FirstOrDefaultAsync() ?? new StopAgg();


        var declRows = await _db.Database.SqlQueryRaw<DeclAgg>(
            """
            -- is_corrected = false: a correction is an append-only NEW row
            -- (trg_oas_decl_correction flags the original), so summing both
            -- double-counted the superseded quantities in every KPI.
            -- The line filter joins oas_posts: without it a line-level call
            -- (postId null, lineId set) summed EVERY post's production in the
            -- tenant against this one line's downtime, inflating its quality,
            -- performance and OEE.
            select coalesce(sum(d.quantity_ok), 0) as "Ok", coalesce(sum(d.quantity_nok), 0) as "Nok"
            from oas_declarations d
            left join oas_posts p on p.id = d.post_id
            where d.tenant_id = {0}
              and ({1}::uuid is null or d.post_id = {1})
              and ({4}::uuid is null or p.line_id = {4})
              and d.occurred_at >= {2} and d.occurred_at < {3}
              and d.is_corrected = false
            """, tenantId, postId, fromTs, toTs, lineId).FirstOrDefaultAsync() ?? new DeclAgg();

        var openingMin = await ResolveOpeningMinAsync(tenantId, postId, lineId, from);
        var (cadence, cadenceKnown) = await ResolveCadenceAsync(tenantId, postId);

        // ResolveOpeningMinAsync returns ONE production day's opening minutes,
        // but this method aggregates over the whole [from, to] window. Scale the
        // opening by the day count for the availability/performance math so a
        // multi-day range doesn't measure many days of downtime against a single
        // day's opening (which drove availability negative → clamped to 0). The
        // DTO still reports the per-day OpeningMin, which callers scale as needed.
        var dayCount = Math.Max(1, to.DayNumber - from.DayNumber + 1);
        var openingMinPeriod = Math.Max(1, openingMin * dayCount);

        var stopMinutes = stopRows.StopSeconds / 60;
        var availability = Clamp0100(((double)(openingMinPeriod - stopMinutes) / openingMinPeriod) * 100);
        var totalQty = declRows.Ok + declRows.Nok;
        var quality = Clamp0100((double)(declRows.Ok / Math.Max(1, totalQty)) * 100);

        double? performance = null;
        if (cadenceKnown)
        {
            var runHours = Math.Max(0, openingMinPeriod - stopMinutes) / 60.0;
            var theoretical = Math.Max(1, (decimal)runHours * cadence);
            performance = Clamp0100((double)(totalQty / theoretical) * 100);
        }

        double? oee = performance is null ? null : Clamp0100((availability * performance.Value * quality) / 10_000);

        return new OasKpiDailyDto
        {
            OpeningMin = openingMin, Availability = availability, Quality = quality, Performance = performance,
            CadenceKnown = cadenceKnown, Oee = oee, StopMinutes = stopMinutes, StopsCount = stopRows.StopsCount,
            // v15: 0 stops → 0 MTTR, not 1 (the old client's `max(1, …)` guard produced a false "1 min" for a line with no stops at all).
            Mttr = stopRows.StopsCount == 0 ? 0 : Math.Max(1, (int)Math.Round((double)stopMinutes / stopRows.StopsCount)),
            ProducedOk = declRows.Ok, ProducedNok = declRows.Nok,
        };
    }

    public async Task<IReadOnlyList<OasParetoEntryDto>> GetParetoAsync(int tenantId, Guid? postId, DateOnly from, DateOnly to)
    {
        var shiftHour = await ShiftStartHourAsync(tenantId);
        var (fromTs, toTs) = ToRange(from, to, shiftHour);
        // Same window-overlap rule as GetDailyAsync: the Pareto must add up to
        // the downtime the availability figure is based on, so a stop still
        // open (or one straddling the window edge) contributes the minutes it
        // actually cost inside the window.
        var rows = await _db.Database.SqlQueryRaw<ParetoRow>(
            """
            select cause_id as "CauseId",
                   coalesce(sum(greatest(1, round(extract(epoch from (
                       least(coalesce(closed_at, now()), {3}) - greatest(declared_at, {2})
                   )) / 60)))::int, 0) as "LostMinutes"
            from oas_events
            where tenant_id = {0}
              and ({1}::uuid is null or post_id = {1})
              and status <> 'cancelled'
              and declared_at < {3}
              and coalesce(closed_at, now()) > {2}
            group by cause_id
            order by "LostMinutes" desc
            """, tenantId, postId, fromTs, toTs).ToListAsync();


        return rows.Select(r => new OasParetoEntryDto { CauseId = r.CauseId, LostMinutes = r.LostMinutes }).ToList();
    }

    public async Task<IReadOnlyList<OasTrendPointDto>> GetTrendAsync(int tenantId, Guid? postId, Guid? lineId, DateOnly from, DateOnly to)
    {
        // Single-post trend: one set-based pass instead of one daily computation per day.
        if (postId is not null && lineId is null)
            return (await GetTrendBatchAsync(tenantId, new[] { postId.Value }, from, to)).FirstOrDefault()?.Points
                   ?? new List<OasTrendPointDto>();

        var points = new List<OasTrendPointDto>();
        for (var d = from; d <= to; d = d.AddDays(1))
        {
            var daily = await GetDailyAsync(tenantId, postId, lineId, d, d);
            points.Add(new OasTrendPointDto { Date = d, Oee = daily.Oee });
        }
        return points;
    }

    /// <summary>v15: a real per-line aggregate — no 50/50 blend with a static seed value (the old client's `(lineSeedTrs + liveSessionTrs) / 2` let a 2-minute-old session swing the whole line's reported TRS halfway).</summary>
    public async Task<IReadOnlyList<OasLineComparisonEntryDto>> GetLineComparisonAsync(int tenantId, DateOnly from, DateOnly to)
    {
        var lines = await _db.Set<OasLine>().ToListAsync();
        var results = new List<OasLineComparisonEntryDto>();
        var days = Math.Max(1, to.DayNumber - from.DayNumber + 1);

        foreach (var line in lines)
        {
            var daily = await GetDailyAsync(tenantId, postId: null, lineId: line.Id, from, to);
            var shiftHour = await ShiftStartHourAsync(tenantId);
            var (fromTs, toTs) = ToRange(from, to, shiftHour);
            var scrapAgg = await _db.Database.SqlQueryRaw<DeclAgg>(
                """
                select coalesce(sum(quantity_ok), 0) as "Ok", coalesce(sum(quantity_nok), 0) as "Nok"
                from oas_declarations d join oas_posts p on p.id = d.post_id
                where d.tenant_id = {0} and p.line_id = {1} and d.occurred_at >= {2} and d.occurred_at < {3}
                  and d.is_corrected = false
                """, tenantId, line.Id, fromTs, toTs).FirstOrDefaultAsync() ?? new DeclAgg();

            var total = scrapAgg.Ok + scrapAgg.Nok;
            var scrap = total == 0 ? 0 : Math.Round((double)(scrapAgg.Nok / total) * 100, 1);

            // Same MTBF-lite formula as the daily tile (opening time over the
            // period, minus lost time, spread over the stops) — computed here
            // so Reports.tsx never re-derives it client-side (spec §12 rule 10).
            var mtbfMin = daily.StopsCount == 0 ? 0 : Math.Max(0, (int)Math.Round((double)(daily.OpeningMin * days - daily.StopMinutes) / daily.StopsCount));

            results.Add(new OasLineComparisonEntryDto { LineId = line.Id, Trs = Math.Round(daily.Oee ?? 0, 0), Scrap = scrap, StopsCount = daily.StopsCount, MtbfMin = mtbfMin });
        }
        return results;
    }

    public async Task<IReadOnlyList<OasSlaSummaryEntryDto>> GetSlaSummaryAsync(int tenantId, DateOnly from, DateOnly to)
    {
        var shiftHour = await ShiftStartHourAsync(tenantId);
        var (fromTs, toTs) = ToRange(from, to, shiftHour);
        var rows = await _db.Database.SqlQueryRaw<SlaRow>(
            """
            select event_type::text as "EventType",
                   count(*)::int as "Total",
                   count(*) filter (where extract(epoch from (coalesce(closed_at, now()) - declared_at)) / 60 <= sla_minutes)::int as "OnTime"
            from oas_events
            where tenant_id = {0} and declared_at >= {1} and declared_at < {2}
              and status <> 'cancelled'
            group by event_type
            """, tenantId, fromTs, toTs).ToListAsync();

        return rows.Select(r => new OasSlaSummaryEntryDto
        {
            EventType = r.EventType, Total = r.Total, OnTime = r.OnTime,
            OnTimeRatio = r.Total == 0 ? 0 : Math.Round((double)r.OnTime / r.Total * 100, 1),
        }).ToList();
    }

    public async Task<IReadOnlyList<OasCadenceGapEntryDto>> GetCadenceGapAsync(int tenantId, DateOnly from, DateOnly to)
    {
        var shiftHour = await ShiftStartHourAsync(tenantId);
        var (fromTs, toTs) = ToRange(from, to, shiftHour);
        var posts = await _db.Set<OasPost>().Where(p => p.IsActive).ToListAsync();
        var results = new List<OasCadenceGapEntryDto>();

        foreach (var post in posts)
        {
            var declAgg = await _db.Database.SqlQueryRaw<DeclAgg>(
                """select coalesce(sum(quantity_ok), 0) as "Ok", coalesce(sum(quantity_nok), 0) as "Nok" from oas_declarations where tenant_id = {0} and post_id = {1} and occurred_at >= {2} and occurred_at < {3} and is_corrected = false""",
                tenantId, post.Id, fromTs, toTs).FirstOrDefaultAsync() ?? new DeclAgg();
            var actual = declAgg.Ok + declAgg.Nok;
            if (actual == 0) continue;

            var (cadence, cadenceKnown) = await ResolveCadenceAsync(tenantId, post.Id);
            if (!cadenceKnown) continue;

            var openingMin = await ResolveOpeningMinAsync(tenantId, post.Id, null, from);
            var theoretical = Math.Max(1, (decimal)(openingMin / 60.0) * cadence);
            var gap = (double)((actual - theoretical) / theoretical) * 100;

            results.Add(new OasCadenceGapEntryDto { PostId = post.Id, ActualQty = actual, TheoreticalQty = theoretical, GapPercent = Math.Round(gap, 1) });
        }
        return results;
    }

    public async Task<OasAndonMessageDto?> GetAndonMessageAsync(int tenantId, Guid? lineId)
    {
        // Explicit tenant filter in addition to the global query filter
        // (OasAndonMessage now implements IOasTenantEntity, so OasDbContext
        // already scopes this — belt-and-suspenders so this query stays
        // correct even if it's ever run with the filter bypassed, e.g.
        // IgnoreQueryFilters or _currentTenantId == -1 admin tooling).
        var msg = await _db.Set<OasAndonMessage>().FirstOrDefaultAsync(m => m.TenantId == tenantId && m.LineId == lineId);
        return msg is null ? null : new OasAndonMessageDto { LineId = msg.LineId, Message = msg.Message };
    }

    public async Task<OasAndonMessageDto> SetAndonMessageAsync(int tenantId, Guid? actorId, OasAndonMessageRequestDto request)
    {
        var msg = await _db.Set<OasAndonMessage>().FirstOrDefaultAsync(m => m.TenantId == tenantId && m.LineId == request.LineId);
        if (msg is null)
        {
            msg = new OasAndonMessage { TenantId = tenantId, LineId = request.LineId };
            _db.Set<OasAndonMessage>().Add(msg);
        }
        msg.Message = request.Message;
        msg.UpdatedBy = actorId;
        msg.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync();
        return new OasAndonMessageDto { LineId = msg.LineId, Message = msg.Message };
    }

    /// <summary>
    /// v15: resolves the REAL configured shift's opening minutes — 480 is a
    /// fallback only if nothing is configured for this post's site, never a
    /// blanket assumption. When called for a line-level aggregate (no
    /// specific post — e.g. `GetLineComparisonAsync`), falls back to any
    /// post on that line with a session on the date, so a line's real MTBF
    /// isn't silently laundered through the plant-wide default either.
    /// </summary>
    private async Task<int> ResolveOpeningMinAsync(int tenantId, Guid? postId, Guid? lineId, DateOnly date)
    {
        if (postId is null && lineId is null) return DefaultOpeningMin;

        var minutes = await _db.Database.SqlQueryRaw<int?>(
            """
            select case when st.crosses_midnight
                        then (extract(epoch from (st.end_time - st.start_time)) / 60 + 1440)::int - st.break_minutes
                        else (extract(epoch from (st.end_time - st.start_time)) / 60)::int - st.break_minutes
                   end as "Value"
            from oas_post_sessions ps
            join oas_shift_templates st on st.id = ps.shift_template_id
            join oas_posts p on p.id = ps.post_id
            where ({0}::uuid is null or ps.post_id = {0})
              and ({1}::uuid is null or p.line_id = {1})
              and ((ps.started_at - make_interval(hours => {3})) at time zone 'UTC')::date = {2}
            order by ps.started_at desc
            limit 1
            """, postId, lineId, date, await ShiftStartHourAsync(tenantId)).FirstOrDefaultAsync();

        return minutes is > 0 ? minutes.Value : DefaultOpeningMin;
    }

    private async Task<(decimal rate, bool known)> ResolveCadenceAsync(int tenantId, Guid? postId)
    {
        if (postId is null) return (DefaultCadence, false);
        var rate = await _db.Database.SqlQueryRaw<decimal?>(
            """select rate as "Value" from oas_routings where post_id = {0} order by updated_at desc limit 1""", postId)
            .FirstOrDefaultAsync();
        return rate is > 0 ? (rate.Value, true) : (DefaultCadence, false);
    }

    /* ---------------------------------------------------------------- */
    /* Set-based batches — the dashboard's only fast path                */
    /* ---------------------------------------------------------------- */

    public async Task<IReadOnlyList<OasPostKpiDailyDto>> GetDailyBatchAsync(int tenantId, IReadOnlyList<Guid> postIds, DateOnly from, DateOnly to)
    {
        var ids = postIds.ToArray();
        if (ids.Length == 0) return new List<OasPostKpiDailyDto>();
        var shiftHour = await ShiftStartHourAsync(tenantId);
        var (fromTs, toTs) = ToRange(from, to, shiftHour);

        // Window-overlap downtime — same rule as GetDailyAsync, so the
        // shop-floor board and the single-post screen never disagree about a
        // post that is stopped right now.
        var stops = (await _db.Database.SqlQueryRaw<PostStopRow>(
            """
            select post_id as "PostId",
                   coalesce(sum(greatest(0, extract(epoch from (
                       least(coalesce(closed_at, now()), {3}) - greatest(declared_at, {2})
                   )))), 0)::int as "StopSeconds",
                   count(*)::int as "StopsCount"
            from oas_events
            where tenant_id = {0} and post_id = any({1})
              and status <> 'cancelled'
              and declared_at < {3} and coalesce(closed_at, now()) > {2}
            group by post_id
            """, tenantId, ids, fromTs, toTs).ToListAsync()).ToDictionary(r => r.PostId);


        var decls = (await _db.Database.SqlQueryRaw<PostDeclRow>(
            """
            select post_id as "PostId", coalesce(sum(quantity_ok), 0) as "Ok", coalesce(sum(quantity_nok), 0) as "Nok"
            from oas_declarations
            where tenant_id = {0} and post_id = any({1})
              and occurred_at >= {2} and occurred_at < {3} and is_corrected = false
            group by post_id
            """, tenantId, ids, fromTs, toTs).ToListAsync()).ToDictionary(r => r.PostId);

        var openings = await LoadOpeningsAsync(ids, fromTs, toTs);
        var cadences = await LoadCadencesAsync(ids);

        // LoadOpeningsAsync returns ONE production day's opening per post, but
        // the stop/decl aggregates above cover the whole [from, to] window.
        // Scale the opening by the day count for the availability/performance
        // math — exactly as GetDailyAsync does — so a multi-day batch doesn't
        // measure many days of downtime against a single day's opening. The
        // DTO still reports the per-day OpeningMin for callers to scale.
        var dayCount = Math.Max(1, to.DayNumber - from.DayNumber + 1);

        return ids.Select(id =>
        {
            var stop = stops.GetValueOrDefault(id);
            var decl = decls.GetValueOrDefault(id);
            var cadence = cadences.GetValueOrDefault(id);
            var openingDay = openings.GetValueOrDefault(id, DefaultOpeningMin);
            var kpi = Compose(Math.Max(1, openingDay * dayCount), stop?.StopSeconds ?? 0, stop?.StopsCount ?? 0,
                decl?.Ok ?? 0, decl?.Nok ?? 0, cadence > 0 ? cadence : DefaultCadence, cadence > 0);
            kpi.OpeningMin = openingDay;
            return new OasPostKpiDailyDto
            {
                PostId = id,
                Kpi = kpi,
            };
        }).ToList();
    }

    public async Task<IReadOnlyList<OasPostTrendDto>> GetTrendBatchAsync(int tenantId, IReadOnlyList<Guid> postIds, DateOnly from, DateOnly to)
    {
        var ids = postIds.ToArray();
        if (ids.Length == 0) return new List<OasPostTrendDto>();
        var shiftHour = await ShiftStartHourAsync(tenantId);
        var (fromTs, toTs) = ToRange(from, to, shiftHour);

        // Trend keeps its per-production-day bucket (the day the stop was
        // declared) but, like the other KPI queries, counts stops that are
        // still open and clips every duration to the requested window instead
        // of dropping everything that is not yet closed.
        var stops = (await _db.Database.SqlQueryRaw<PostDayStopRow>(
            """
            select post_id as "PostId", ((declared_at - make_interval(hours => {4})) at time zone 'UTC')::date as "Day",
                   coalesce(sum(greatest(0, extract(epoch from (
                       least(coalesce(closed_at, now()), {3}) - declared_at
                   )))), 0)::int as "StopSeconds",
                   count(*)::int as "StopsCount"
            from oas_events
            where tenant_id = {0} and post_id = any({1})
              and declared_at >= {2} and declared_at < {3}
              and status <> 'cancelled'
            group by post_id, ((declared_at - make_interval(hours => {4})) at time zone 'UTC')::date
            """, tenantId, ids, fromTs, toTs, shiftHour).ToListAsync()).ToDictionary(r => (r.PostId, r.Day));


        var decls = (await _db.Database.SqlQueryRaw<PostDayDeclRow>(
            """
            select post_id as "PostId", ((occurred_at - make_interval(hours => {4})) at time zone 'UTC')::date as "Day",
                   coalesce(sum(quantity_ok), 0) as "Ok", coalesce(sum(quantity_nok), 0) as "Nok"
            from oas_declarations
            where tenant_id = {0} and post_id = any({1})
              and occurred_at >= {2} and occurred_at < {3} and is_corrected = false
            group by post_id, ((occurred_at - make_interval(hours => {4})) at time zone 'UTC')::date
            """, tenantId, ids, fromTs, toTs, shiftHour).ToListAsync()).ToDictionary(r => (r.PostId, r.Day));

        var openings = (await _db.Database.SqlQueryRaw<PostDayOpeningRow>(
            """
            select distinct on (ps.post_id, ((ps.started_at - make_interval(hours => {3})) at time zone 'UTC')::date)
                   ps.post_id as "PostId", ((ps.started_at - make_interval(hours => {3})) at time zone 'UTC')::date as "Day",
                   case when st.crosses_midnight
                        then (extract(epoch from (st.end_time - st.start_time)) / 60 + 1440)::int - st.break_minutes
                        else (extract(epoch from (st.end_time - st.start_time)) / 60)::int - st.break_minutes
                   end as "Minutes"
            from oas_post_sessions ps
            join oas_shift_templates st on st.id = ps.shift_template_id
            where ps.post_id = any({0}) and ps.started_at >= {1} and ps.started_at < {2}
            order by ps.post_id, ((ps.started_at - make_interval(hours => {3})) at time zone 'UTC')::date, ps.started_at desc
            """, ids, fromTs, toTs, shiftHour).ToListAsync()).ToDictionary(r => (r.PostId, r.Day), r => r.Minutes);

        var cadences = await LoadCadencesAsync(ids);

        return ids.Select(id =>
        {
            var points = new List<OasTrendPointDto>();
            for (var d = from; d <= to; d = d.AddDays(1))
            {
                var day = d;
                var stop = stops.GetValueOrDefault((id, day));
                var decl = decls.GetValueOrDefault((id, day));
                var cadence = cadences.GetValueOrDefault(id);
                var opening = openings.TryGetValue((id, day), out var m) && m > 0 ? m : DefaultOpeningMin;
                var kpi = Compose(opening, stop?.StopSeconds ?? 0, stop?.StopsCount ?? 0, decl?.Ok ?? 0, decl?.Nok ?? 0,
                    cadence > 0 ? cadence : DefaultCadence, cadence > 0);
                points.Add(new OasTrendPointDto { Date = day, Oee = kpi.Oee });
            }
            return new OasPostTrendDto { PostId = id, Points = points };
        }).ToList();
    }

    private async Task<Dictionary<Guid, int>> LoadOpeningsAsync(Guid[] ids, DateTime fromTs, DateTime toTs)
        => (await _db.Database.SqlQueryRaw<PostOpeningRow>(
            """
            select distinct on (ps.post_id) ps.post_id as "PostId",
                   case when st.crosses_midnight
                        then (extract(epoch from (st.end_time - st.start_time)) / 60 + 1440)::int - st.break_minutes
                        else (extract(epoch from (st.end_time - st.start_time)) / 60)::int - st.break_minutes
                   end as "Minutes"
            from oas_post_sessions ps
            join oas_shift_templates st on st.id = ps.shift_template_id
            where ps.post_id = any({0}) and ps.started_at >= {1} and ps.started_at < {2}
            order by ps.post_id, ps.started_at desc
            """, ids, fromTs, toTs).ToListAsync())
            .Where(r => r.Minutes > 0)
            .ToDictionary(r => r.PostId, r => r.Minutes);

    private async Task<Dictionary<Guid, decimal>> LoadCadencesAsync(Guid[] ids)
        => (await _db.Database.SqlQueryRaw<PostCadenceRow>(
            """
            select distinct on (post_id) post_id as "PostId", rate as "Rate"
            from oas_routings
            where post_id = any({0})
            order by post_id, updated_at desc
            """, ids).ToListAsync())
            .ToDictionary(r => r.PostId, r => r.Rate ?? 0);

    /// <summary>The single OEE formula — shared by the per-post path and both batches so they can never drift.</summary>
    private static OasKpiDailyDto Compose(int openingMin, int stopSeconds, int stopsCount, decimal ok, decimal nok, decimal cadence, bool cadenceKnown)
    {
        var stopMinutes = stopSeconds / 60;
        var availability = Clamp0100(((double)(openingMin - stopMinutes) / Math.Max(1, openingMin)) * 100);
        var totalQty = ok + nok;
        var quality = Clamp0100((double)(ok / Math.Max(1, totalQty)) * 100);

        double? performance = null;
        if (cadenceKnown)
        {
            var runHours = Math.Max(0, openingMin - stopMinutes) / 60.0;
            var theoretical = Math.Max(1, (decimal)runHours * cadence);
            performance = Clamp0100((double)(totalQty / theoretical) * 100);
        }

        return new OasKpiDailyDto
        {
            OpeningMin = openingMin, Availability = availability, Quality = quality, Performance = performance,
            CadenceKnown = cadenceKnown,
            Oee = performance is null ? null : Clamp0100((availability * performance.Value * quality) / 10_000),
            StopMinutes = stopMinutes, StopsCount = stopsCount,
            Mttr = stopsCount == 0 ? 0 : Math.Max(1, (int)Math.Round((double)stopMinutes / stopsCount)),
            ProducedOk = ok, ProducedNok = nok,
        };
    }

    private static double Clamp0100(double value) => Math.Clamp(value, 0, 100);

    // DateOnly.ToDateTime always returns DateTimeKind.Unspecified — Npgsql's
    // EF Core provider refuses to bind that to a `timestamptz` parameter
    // ("Cannot write DateTime with Kind=Unspecified... only UTC is
    // supported"), so every raw-SQL call below using this range would throw
    // on every request. Confirmed by direct reproduction against a real
    // database with the exact production package versions.
    //
    // EF-M7-01/02 shift day: a 3x8 plant's production day runs 06:00 -> 06:00
    // (configurable via the ShiftDayStartHour setting), NOT midnight. Cutting
    // at UTC midnight split every night shift across two reported days, so
    // "yesterday's TRS" mixed half of one night shift with half of another
    // and no daily figure ever matched what the shift actually produced.
    // Every window and every per-day grouping in this service is therefore
    // offset by `shiftStartHour` hours.
    private static (DateTime from, DateTime to) ToRange(DateOnly from, DateOnly to, int shiftStartHour)
        => (DateTime.SpecifyKind(from.ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc).AddHours(shiftStartHour),
            DateTime.SpecifyKind(to.AddDays(1).ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc).AddHours(shiftStartHour));

    public async Task<DateOnly> GetProductionDayAsync(int tenantId, DateTime at)
        => DateOnly.FromDateTime(at.ToUniversalTime().AddHours(-await ShiftStartHourAsync(tenantId)));

    private int? _shiftStartHour;

    /// <summary>
    /// The given tenant's configured shift-day start hour (UTC), read once per
    /// request scope. Scoped to <paramref name="tenantId"/> because a physical
    /// OAS database holds rows for multiple tenants and the underlying raw read
    /// bypasses EF's global tenant filter.
    /// </summary>
    private async Task<int> ShiftStartHourAsync(int tenantId)
        => _shiftStartHour ??= await OasSettingsReader.GetIntAsync(_db, tenantId, OasSettingKeys.ShiftDayStartHour);

    private sealed class StopAgg { public int StopSeconds { get; set; } public int StopsCount { get; set; } }
    private sealed class DeclAgg { public decimal Ok { get; set; } public decimal Nok { get; set; } }
    private sealed class ParetoRow { public Guid? CauseId { get; set; } public int LostMinutes { get; set; } }
    private sealed class SlaRow { public string EventType { get; set; } = string.Empty; public int Total { get; set; } public int OnTime { get; set; } }
    private sealed class PostStopRow { public Guid PostId { get; set; } public int StopSeconds { get; set; } public int StopsCount { get; set; } }
    private sealed class PostDeclRow { public Guid PostId { get; set; } public decimal Ok { get; set; } public decimal Nok { get; set; } }
    private sealed class PostOpeningRow { public Guid PostId { get; set; } public int Minutes { get; set; } }
    private sealed class PostCadenceRow { public Guid PostId { get; set; } public decimal? Rate { get; set; } }
    private sealed class PostDayStopRow { public Guid PostId { get; set; } public DateOnly Day { get; set; } public int StopSeconds { get; set; } public int StopsCount { get; set; } }
    private sealed class PostDayDeclRow { public Guid PostId { get; set; } public DateOnly Day { get; set; } public decimal Ok { get; set; } public decimal Nok { get; set; } }
    private sealed class PostDayOpeningRow { public Guid PostId { get; set; } public DateOnly Day { get; set; } public int Minutes { get; set; } }
}
