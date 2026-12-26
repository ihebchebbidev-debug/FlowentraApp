using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using MyApi.Modules.Roles.Services;
using System.Security.Claims;

namespace MyApi.Infrastructure
{
    /// <summary>
    /// Global RBAC enforcement.
    ///
    /// Historically only a handful of controllers carried [RequirePermission], so for
    /// every other module the role/permission system was enforced by the frontend UI
    /// only — any authenticated user could call the API directly and act regardless of
    /// their role. This filter closes that gap centrally: it maps a controller to its
    /// permission module and the HTTP verb to an action, then requires the caller's
    /// role to grant it.
    ///
    /// Design notes:
    ///  • MainAdminUser (tenant owner) bypasses — same rule as RequirePermissionAttribute.
    ///  • Controllers NOT in <see cref="ControllerModuleMap"/> are untouched (auth, me,
    ///    sync, lookups, uploads, numbering, health, dashboards, etc. have no
    ///    permission module and must stay reachable).
    ///  • An endpoint that already declares [RequirePermission] or [AllowAnonymous] is
    ///    left to that attribute — this filter never double-enforces or blocks a public
    ///    route.
    ///  • Verb→action is coarse by design (GET→read, POST→create, PUT/PATCH→update,
    ///    DELETE→delete). Fine-grained actions (approve/convert/assign/export) remain the
    ///    job of an explicit [RequirePermission] on that action; this is the safety net.
    ///  • A one-time startup baseline (Program.cs) grants every existing active role the
    ///    full matrix, so switching enforcement on does not lock out current users.
    /// </summary>
    public sealed class ModulePermissionFilter : IAsyncAuthorizationFilter
    {
        // Controller name (without the "Controller" suffix) → permission module.
        // Only modules whose matrix has the full create/read/update/delete set are mapped,
        // so the verb→action projection below can never resolve to an action the module
        // does not define (which the baseline could not have granted → false lockout).
        private static readonly Dictionary<string, string> ControllerModuleMap = new(StringComparer.OrdinalIgnoreCase)
        {
            // CRM
            { "Contacts", "contacts" },
            { "ContactActivities", "contacts" },
            { "ContactNotes", "contacts" },
            { "ContactTags", "contacts" },
            { "Articles", "articles" },
            { "ArticleGroups", "articles" },
            { "ArticleNotes", "articles" },
            { "Offers", "offers" },
            { "Sales", "sales" },
            { "Deals", "deals" },
            // Field service
            { "Installations", "installations" },
            { "InstallationNotes", "installations" },
            { "ServiceOrders", "service_orders" },
            { "Dispatches", "dispatches" },
            { "Planning", "dispatcher" },
            { "PlanningProfiles", "dispatcher" },
            { "PlannedLineEntries", "dispatcher" },
            // Projects & tasks (one permission module for the whole feature). Tasks are
            // entity-agnostic, so their reads also surface on calendar/dashboard/search —
            // a role without projects:read correctly stops seeing project data everywhere.
            // Verb→action is coarse (a POST such as move/assign maps to create); fine-grained
            // control can be layered with an explicit [RequirePermission] on those actions.
            { "Projects", "projects" },
            { "ProjectColumns", "projects" },
            { "Tasks", "projects" },
            { "RecurringTasks", "projects" },
            { "TaskAttachments", "projects" },
            { "TaskChecklists", "projects" },
            { "TaskComments", "projects" },
            { "TaskTimeEntries", "projects" },
            // Workflow automation (the whole engine is one permission module). Webhook ingest
            // (WorkflowWebhooks) is intentionally excluded — it is [AllowAnonymous] and
            // authenticates per-trigger by token, so this filter skips it anyway. Verb→action
            // is coarse (a POST such as activate/promote/trigger-manual/reconcile maps to
            // create); fine-grained control can be layered with an explicit [RequirePermission].
            { "WorkflowDefinitions", "workflow_automation" },
            { "WorkflowExecutions", "workflow_automation" },
            { "WorkflowApprovals", "workflow_automation" },
            { "WorkflowReconciliation", "workflow_automation" },
            // Admin / ops
            { "Hr", "hr" },
            { "ExternalEndpoints", "external_endpoints" },
            // NOTE: AppSettings is deliberately NOT mapped. Its write already carries a
            // stricter inline admin guard (login_type=admin), and its GET is read by
            // regular users in core flows (e.g. the JobConversionMode key on the dispatch
            // / service-order / convert screens), so enforcing settings:read here would
            // break those workflows for restricted or newly-created roles.
        };

        public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
        {
            // Another filter (e.g. [Authorize] producing 401, or an explicit
            // [RequirePermission]) already decided the outcome.
            if (context.Result != null) return;

            // Public endpoints opt out explicitly.
            if (context.ActionDescriptor.EndpointMetadata.OfType<IAllowAnonymous>().Any())
                return;

            // Leave endpoints that carry their own fine-grained [RequirePermission].
            if (context.Filters.OfType<RequirePermissionAttribute>().Any())
                return;

            if (context.ActionDescriptor is not ControllerActionDescriptor cad)
                return;

            if (!ControllerModuleMap.TryGetValue(cad.ControllerName, out var module))
                return; // Unmapped controller — no permission module, nothing to enforce.

            var user = context.HttpContext.User;
            if (user?.Identity?.IsAuthenticated != true)
                return; // Let the [Authorize] filter emit 401.

            // Tenant owner / main admin: full access, no per-module grants stored.
            var userType = user.FindFirst("UserType")?.Value;
            if (string.Equals(userType, "MainAdminUser", StringComparison.OrdinalIgnoreCase))
                return;
            if (string.Equals(user.FindFirst("login_type")?.Value, "admin", StringComparison.OrdinalIgnoreCase))
                return;

            var action = MapMethodToAction(context.HttpContext.Request.Method);

            var idClaim = user.FindFirst("UserId")?.Value
                          ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value;

            var permissionService = context.HttpContext.RequestServices.GetService(typeof(IPermissionService)) as IPermissionService;
            var allowed = false;
            if (permissionService != null && int.TryParse(idClaim, out var userId))
            {
                allowed = await permissionService.UserHasPermissionAsync(userId, module, action);
            }

            if (!allowed)
            {
                context.Result = new ObjectResult(new
                {
                    success = false,
                    error = new
                    {
                        code = "FORBIDDEN",
                        message = $"Missing permission '{module}:{action}'"
                    }
                })
                { StatusCode = StatusCodes.Status403Forbidden };
            }
        }

        private static string MapMethodToAction(string method) => method.ToUpperInvariant() switch
        {
            "GET" or "HEAD" => "read",
            "POST" => "create",
            "PUT" or "PATCH" => "update",
            "DELETE" => "delete",
            _ => "read"
        };
    }
}
