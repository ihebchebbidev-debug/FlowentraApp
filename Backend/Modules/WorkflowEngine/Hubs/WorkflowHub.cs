using System;
using System.Linq;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using MyApi.Infrastructure;

namespace MyApi.Modules.WorkflowEngine.Hubs
{
    /// <summary>
    /// SignalR hub for real-time workflow execution updates.
    /// Clients can join specific workflow groups to receive targeted notifications.
    /// B1: requires authentication — the token arrives as ?access_token= on the
    /// hub URL (wired via JwtBearerEvents.OnMessageReceived in Program.cs), so an
    /// anonymous client can no longer subscribe to workflow execution events.
    ///
    /// MULTI-TENANCY: every group is prefixed with the connection's company tenant
    /// ("t{tenantId}:...") and WorkflowNotificationService broadcasts to the same
    /// prefix (derived from the executing DbContext's tenant). Without this, any
    /// authenticated user could JoinAllWorkflows()/JoinWorkflowGroup(id) and receive
    /// another company's execution events (entity ids, node outputs, errors) in the
    /// same database. A regular user is hard-pinned to the company in their token and
    /// can never subscribe to another; admins/company-switchers scope to the company
    /// they pass as ?companyTenantId= (validated/mapped server-side).
    /// </summary>
    [Authorize]
    public class WorkflowHub : Hub
    {
        private readonly ILogger<WorkflowHub> _logger;

        public WorkflowHub(ILogger<WorkflowHub> logger)
        {
            _logger = logger;
        }

        /// <summary>Company tenant id resolved once per connection; used for every group name.</summary>
        private int TenantId =>
            Context.Items.TryGetValue("CompanyTenantId", out var v) && v is int i ? i : 0;

        /// <summary>
        /// Resolve the connection's company (data) tenant id from the JWT, never from an
        /// untrusted client value for regular users. Mirrors TenantMiddleware's rules.
        /// </summary>
        private int ResolveCompanyTenantId()
        {
            var user = Context.User;
            var loginType = user?.FindFirst("login_type")?.Value;
            var canSwitch = user?.FindFirst("can_switch_company")?.Value;

            // Regular user (not company-switch enabled): pinned to the token's company.
            if (string.Equals(loginType, "user", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(canSwitch, "true", StringComparison.OrdinalIgnoreCase))
            {
                return int.TryParse(user?.FindFirst("tenant_id")?.Value, out var claimTenant) ? claimTenant : 0;
            }

            // Admin / MainAdmin / company-switch: honor the requested company, mapped to a
            // data tenant id against the connection's database (unknown/default → 0).
            var http = Context.GetHttpContext();
            var dbSlug = http?.Request.Headers["X-Tenant"].FirstOrDefault()?.Trim().ToLowerInvariant();
            int.TryParse(http?.Request.Query["companyTenantId"].FirstOrDefault(), out var requested);
            return TenantSlugCache.ToDataTenantId(dbSlug, requested);
        }

        /// <summary>
        /// Join a specific workflow's notification group.
        /// </summary>
        public async Task JoinWorkflowGroup(int workflowId)
        {
            var groupName = $"t{TenantId}:workflow-{workflowId}";
            await Groups.AddToGroupAsync(Context.ConnectionId, groupName);
            _logger.LogDebug("Client {ConnectionId} joined workflow group {GroupName}",
                Context.ConnectionId, groupName);
        }

        /// <summary>
        /// Leave a specific workflow's notification group.
        /// </summary>
        public async Task LeaveWorkflowGroup(int workflowId)
        {
            var groupName = $"t{TenantId}:workflow-{workflowId}";
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, groupName);
            _logger.LogDebug("Client {ConnectionId} left workflow group {GroupName}",
                Context.ConnectionId, groupName);
        }

        /// <summary>
        /// Join the "all-workflows" group to receive all workflow notifications.
        /// Useful for dashboard views that monitor all workflows.
        /// </summary>
        public async Task JoinAllWorkflows()
        {
            var groupName = $"t{TenantId}:all-workflows";
            await Groups.AddToGroupAsync(Context.ConnectionId, groupName);
            _logger.LogDebug("Client {ConnectionId} joined {GroupName}", Context.ConnectionId, groupName);
        }

        /// <summary>
        /// Leave the "all-workflows" group.
        /// </summary>
        public async Task LeaveAllWorkflows()
        {
            var groupName = $"t{TenantId}:all-workflows";
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, groupName);
            _logger.LogDebug("Client {ConnectionId} left {GroupName}", Context.ConnectionId, groupName);
        }

        public override async Task OnConnectedAsync()
        {
            Context.Items["CompanyTenantId"] = ResolveCompanyTenantId();
            _logger.LogInformation("Client connected: {ConnectionId} (tenant {TenantId})", Context.ConnectionId, TenantId);
            await base.OnConnectedAsync();
        }

        public override async Task OnDisconnectedAsync(Exception? exception)
        {
            _logger.LogInformation("Client disconnected: {ConnectionId}", Context.ConnectionId);
            await base.OnDisconnectedAsync(exception);
        }
    }
}
