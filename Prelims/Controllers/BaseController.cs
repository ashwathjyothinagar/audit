using System;
using System.Collections.Generic;
using System.Linq;
using System.Web;
using System.Web.Mvc;

namespace Prelims.Controllers
{
    [Authorize(Roles = "Admin")]
    public class BaseController : Controller
    {
        private const string AllowedMenusSessionKey = "__AllowedMenus";

        // Cache MenuActions (built once per app domain)
        private static readonly Lazy<Dictionary<string, string>> ActionToMenuId =
            new Lazy<Dictionary<string, string>>(() => BuildActionMap(), isThreadSafe: true);

        private static readonly Lazy<Dictionary<string, HashSet<string>>> ControllerToMenuIds =
            new Lazy<Dictionary<string, HashSet<string>>>(() => BuildControllerMenuMap(), isThreadSafe: true);

        protected override void OnActionExecuting(ActionExecutingContext filterContext)
        {
            var request = filterContext.HttpContext.Request;

            if (IsAjaxLikeRequest(request))
            {
                base.OnActionExecuting(filterContext);
                return;
            }

            // Do not perform redirects for child actions (e.g. BreakWidget)
            if (filterContext.IsChildAction)
            {
                base.OnActionExecuting(filterContext);
                return;
            }

            bool allowAnonymous =
                filterContext.ActionDescriptor.IsDefined(typeof(AllowAnonymousAttribute), inherit: true) ||
                filterContext.ActionDescriptor.ControllerDescriptor.IsDefined(typeof(AllowAnonymousAttribute), inherit: true);

            if (allowAnonymous)
            {
                base.OnActionExecuting(filterContext);
                return;
            }

            USERINFO userInfo = Session["UserInfo"] as USERINFO;
            if (userInfo == null)
            {
                filterContext.Result = new RedirectResult("~/Account/Login");
                base.OnActionExecuting(filterContext);
                return;
            }

            var currentController = (filterContext.RouteData.Values["controller"] ?? string.Empty).ToString();
            var currentAction = (filterContext.RouteData.Values["action"] ?? string.Empty).ToString();

            var cacheKey = GetAllowedMenusCacheKey(userInfo);

            // user+role specific cache
            var allowedMenus = Session[cacheKey] as List<string>;
            if (allowedMenus == null)
            {
                allowedMenus = new List<string>();

                if (userInfo.TitleOrderRoleId.HasValue)
                {
                    using (var db = new FntEntities())
                    {
                        allowedMenus = db.Database.SqlQuery<string>(
                            @"SELECT m.Name
                              FROM TitleOrderRoleMenus rm
                              INNER JOIN TitleOrderMenus m ON rm.TitleOrderMenuId = m.Id
                              WHERE rm.TitleOrderRoleId = @p0",
                            userInfo.TitleOrderRoleId.Value).ToList();
                    }
                }

                if (!allowedMenus.Any(x => x.Equals("Home", StringComparison.OrdinalIgnoreCase)))
                {
                    allowedMenus.Add("Home");
                }

                Session[cacheKey] = allowedMenus;
            }

            bool isAllowed = false;
            var allowedSet = new HashSet<string>(allowedMenus, StringComparer.OrdinalIgnoreCase);

            var key = MakeKey(currentController, currentAction);
            string menuId;
            HashSet<string> menuSet;
            if (ActionToMenuId.Value.TryGetValue(key, out menuId))
            {
                if (allowedSet.Contains(menuId))
                {
                    isAllowed = true;
                }
            }
            else if (ControllerToMenuIds.Value.TryGetValue(currentController, out menuSet))
            {
                foreach (var m in menuSet)
                {
                    if (allowedSet.Contains(m))
                    {
                        isAllowed = true;
                        break;
                    }
                }
            }

            if (!isAllowed)
            {
                filterContext.Result = new RedirectResult("~/Home/Unauthorized");
                base.OnActionExecuting(filterContext);
                return;
            }

            ViewBag.AllowedMenus = allowedMenus;

            base.OnActionExecuting(filterContext);
        }

        private static string GetAllowedMenusCacheKey(USERINFO user)
        {
            var uid = user?.USERID ?? 0;
            var rid = user?.TitleOrderRoleId ?? 0;
            return $"{AllowedMenusSessionKey}:{uid}:{rid}";
        }

        private static string MakeKey(string controller, string action)
            => (controller ?? "").Trim() + "." + (action ?? "").Trim();

        private static Dictionary<string, string> BuildActionMap()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in MenuActions.GetMenuActions())
            {
                var key = MakeKey(m.Controller, m.Action);
                if (!map.ContainsKey(key))
                    map[key] = m.MenuId;
            }
            return map;
        }

        private static Dictionary<string, HashSet<string>> BuildControllerMenuMap()
        {
            var map = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in MenuActions.GetMenuActions())
            {
                HashSet<string> set;
                if (!map.TryGetValue(m.Controller, out set))
                {
                    set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    map[m.Controller] = set;
                }
                set.Add(m.MenuId);
            }
            return map;
        }

        // Treat common XHR/JSON patterns as AJAX for bypass
        private static bool IsAjaxLikeRequest(HttpRequestBase request)
        {
            try
            {
                if (request.IsAjaxRequest())
                    return true;

                var xrw = request.Headers["X-Requested-With"];
                if (!string.IsNullOrEmpty(xrw) && xrw.Equals("XMLHttpRequest", StringComparison.OrdinalIgnoreCase))
                    return true;

                var accept = request.AcceptTypes != null ? string.Join(",", request.AcceptTypes) : request.Headers["Accept"];
                if (!string.IsNullOrEmpty(accept) &&
                    (accept.IndexOf("application/json", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     accept.IndexOf("text/json", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     accept.IndexOf("text/javascript", StringComparison.OrdinalIgnoreCase) >= 0))
                    return true;

                var contentType = request.ContentType ?? string.Empty;
                if (contentType.IndexOf("application/json", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            catch { /* be permissive on errors */ }

            return false;
        }
    }

    public class MenuAction
    {
        public string MenuId { get; set; }
        public string Controller { get; set; }
        public string Action { get; set; }
    }

    public static class MenuActions
    {
        public static List<MenuAction> GetMenuActions()
        {
            return new List<MenuAction>
            {
                // Home
                new MenuAction { MenuId = "Home", Controller = "Home", Action = "Index" },
                new MenuAction { MenuId = "Home", Controller = "Home", Action = "About" },
                new MenuAction { MenuId = "Home", Controller = "Home", Action = "Contact" },
                new MenuAction { MenuId = "Home", Controller = "Home", Action = "Unauthorized" },
                new MenuAction { MenuId = "Home", Controller = "Home", Action = "GetShifts" },

                // Home - reports
                new MenuAction { MenuId = "Reports", Controller = "Home", Action = "ShowActiveUsers" },
                new MenuAction { MenuId = "Reports", Controller = "Home", Action = "GetActiveUsersRealTime" },
                new MenuAction { MenuId = "Reports", Controller = "Home", Action = "WorkTimeTracker" },
                new MenuAction { MenuId = "Reports", Controller = "Home", Action = "GetWorkTimeTracker" },
                new MenuAction { MenuId = "Reports", Controller = "Home", Action = "ExportWorkTimeTracker" },
                new MenuAction { MenuId = "Reports", Controller = "Home", Action = "GetUserBreakDetails" },
                new MenuAction { MenuId = "Reports", Controller = "Home", Action = "GetUsers" },
                new MenuAction { MenuId = "Reports", Controller = "Home", Action = "GetReportingManagers" },

                // Audits - main and CRUD
                new MenuAction { MenuId = "Orders", Controller = "Audits", Action = "Index" },
                new MenuAction { MenuId = "Orders", Controller = "Audits", Action = "Details" },
                new MenuAction { MenuId = "Orders", Controller = "Audits", Action = "Edit" },
                new MenuAction { MenuId = "Orders", Controller = "Audits", Action = "Delete" },
                new MenuAction { MenuId = "Orders", Controller = "Audits", Action = "DeleteConfirmed" },

                // Audits - production flow
                new MenuAction { MenuId = "Orders", Controller = "Audits", Action = "Production" },
                new MenuAction { MenuId = "Orders", Controller = "Audits", Action = "TitleOrderTaskIsDone" },
                new MenuAction { MenuId = "Orders", Controller = "Audits", Action = "TitleOrderAlreadyCompleted" },
                new MenuAction { MenuId = "Orders", Controller = "Audits", Action = "AuditAlreadyInprogress" },
                new MenuAction { MenuId = "Orders", Controller = "Audits", Action = "downloadDocument" },
                new MenuAction { MenuId = "Orders", Controller = "Audits", Action = "ViewWriteup" },

                // Audits - order actions
                new MenuAction { MenuId = "Orders", Controller = "Audits", Action = "MoveToPreviousTask" },
                new MenuAction { MenuId = "Orders", Controller = "Audits", Action = "MoveToPreviousTaskConfirmed" },
                new MenuAction { MenuId = "Orders", Controller = "Audits", Action = "Hold" },
                new MenuAction { MenuId = "Orders", Controller = "Audits", Action = "Reject" },
                new MenuAction { MenuId = "Orders", Controller = "Audits", Action = "MakeRush" },
                new MenuAction { MenuId = "Orders", Controller = "Audits", Action = "MakeNormal" },
                new MenuAction { MenuId = "Orders", Controller = "Audits", Action = "MakeRushConfirmed" },
                new MenuAction { MenuId = "Orders", Controller = "Audits", Action = "EditErrors" },
                new MenuAction { MenuId = "Orders", Controller = "Audits", Action = "SaveEditedErrors" },
                new MenuAction { MenuId = "Orders", Controller = "Audits", Action = "GetAuditErrorsData" },

                // Audits - misc AJAX/util
                new MenuAction { MenuId = "Orders", Controller = "Audits", Action = "CheckOrderStatus" },
                new MenuAction { MenuId = "Orders", Controller = "Audits", Action = "GetTimeElapsed" },
                new MenuAction { MenuId = "Orders", Controller = "Audits", Action = "GetAllTasks" },
                new MenuAction { MenuId = "Orders", Controller = "Audits", Action = "GetTaskEmployeesByTitleOrderId" },
                new MenuAction { MenuId = "Orders", Controller = "Audits", Action = "GetErrorCategories" },
                new MenuAction { MenuId = "Orders", Controller = "Audits", Action = "GetErrorTypes" },

                // Audits - loading
                new MenuAction { MenuId = "Loading", Controller = "Audits", Action = "Create" },
                new MenuAction { MenuId = "Loading", Controller = "Audits", Action = "UploadOrders" },
                new MenuAction { MenuId = "Loading", Controller = "Audits", Action = "SaveUploadedOrders" },
                new MenuAction { MenuId = "Loading", Controller = "Audits", Action = "DownloadSampleExcel" },

                // Audits - reports
                new MenuAction { MenuId = "Reports", Controller = "Audits", Action = "EOD" },
                new MenuAction { MenuId = "Reports", Controller = "Audits", Action = "ExportEOD" },
                new MenuAction { MenuId = "Reports", Controller = "Audits", Action = "ProductionReport" },
                new MenuAction { MenuId = "Reports", Controller = "Audits", Action = "ExportProductionReport" },
                new MenuAction { MenuId = "Reports", Controller = "Audits", Action = "ProductionMetrics" },
                new MenuAction { MenuId = "Reports", Controller = "Audits", Action = "GetProductionMetricsTargets" },
                new MenuAction { MenuId = "Reports", Controller = "Audits", Action = "SaveProductionMetricsTargets" },
                new MenuAction { MenuId = "Reports", Controller = "Audits", Action = "GetProductionMetricsData" },
                new MenuAction { MenuId = "Reports", Controller = "Audits", Action = "OrderCompleted" },
                new MenuAction { MenuId = "Reports", Controller = "Audits", Action = "GetCompletedOrders" },
                new MenuAction { MenuId = "Reports", Controller = "Audits", Action = "UserReport" },
                new MenuAction { MenuId = "Reports", Controller = "Audits", Action = "HourTasks" },
                new MenuAction { MenuId = "Reports", Controller = "Audits", Action = "GetHourlyTaskdOrders" },
                new MenuAction { MenuId = "Reports", Controller = "Audits", Action = "UserDayProduction" },
                new MenuAction { MenuId = "Reports", Controller = "Audits", Action = "GetShifts" },
                new MenuAction { MenuId = "Reports", Controller = "Audits", Action = "SendDialyProducitonReport" },
                new MenuAction { MenuId = "Reports", Controller = "Audits", Action = "PendingOrdersReport" },
                new MenuAction { MenuId = "Reports", Controller = "Audits", Action = "GetPendingOrders" },
                new MenuAction { MenuId = "Reports", Controller = "Audits", Action = "ExportPendingOrdersReport" },
                new MenuAction { MenuId = "Reports", Controller = "Audits", Action = "AttendanceReport" },
                new MenuAction { MenuId = "Reports", Controller = "Audits", Action = "ExportAttendanceReport" },
                new MenuAction { MenuId = "Reports", Controller = "Audits", Action = "ShiftAllowanceReport" },
                new MenuAction { MenuId = "Reports", Controller = "Audits", Action = "GetShiftAllowanceReportData" },
                new MenuAction { MenuId = "Reports", Controller = "Audits", Action = "GetUsersForAttendance" },
                new MenuAction { MenuId = "Reports", Controller = "Audits", Action = "GetReportingManagers" },

                // Audits - live status
                new MenuAction { MenuId = "LiveStatus", Controller = "Audits", Action = "HoldOrders" },
                new MenuAction { MenuId = "LiveStatus", Controller = "Audits", Action = "HoldOrderDetails" },
                new MenuAction { MenuId = "LiveStatus", Controller = "Audits", Action = "UnHold" },
                new MenuAction { MenuId = "LiveStatus", Controller = "Audits", Action = "UnHoldConfirmed" },
                new MenuAction { MenuId = "LiveStatus", Controller = "Audits", Action = "RejectedOrders" },
                new MenuAction { MenuId = "LiveStatus", Controller = "Audits", Action = "GetRejectedOrders" },
                new MenuAction { MenuId = "LiveStatus", Controller = "Audits", Action = "TaskWisePending" },
                new MenuAction { MenuId = "LiveStatus", Controller = "Audits", Action = "TaskWisePendingDetail" },
                new MenuAction { MenuId = "LiveStatus", Controller = "Audits", Action = "RushOrders" },
                new MenuAction { MenuId = "LiveStatus", Controller = "Audits", Action = "RushOrderDetails" },

                // Audits - assignment / search
                new MenuAction { MenuId = "OrderAssignment", Controller = "Audits", Action = "OrderAssignment" },
                new MenuAction { MenuId = "OrderAssignment", Controller = "Audits", Action = "AssignUserToOrder" },
                new MenuAction { MenuId = "Search", Controller = "Audits", Action = "SearchOrder" },

                // Masters
                new MenuAction { MenuId = "Masters", Controller = "AuditRequestTypes", Action = "Index" },
                new MenuAction { MenuId = "Masters", Controller = "AuditRequestTypes", Action = "Details" },
                new MenuAction { MenuId = "Masters", Controller = "AuditRequestTypes", Action = "Create" },
                new MenuAction { MenuId = "Masters", Controller = "AuditRequestTypes", Action = "Edit" },
                new MenuAction { MenuId = "Masters", Controller = "AuditRequestTypes", Action = "Delete" },
                new MenuAction { MenuId = "Masters", Controller = "AuditRequestTypes", Action = "DeleteConfirmed" },

                new MenuAction { MenuId = "Masters", Controller = "AuditSenders", Action = "Index" },
                new MenuAction { MenuId = "Masters", Controller = "AuditSenders", Action = "Details" },
                new MenuAction { MenuId = "Masters", Controller = "AuditSenders", Action = "Create" },
                new MenuAction { MenuId = "Masters", Controller = "AuditSenders", Action = "Edit" },
                new MenuAction { MenuId = "Masters", Controller = "AuditSenders", Action = "Delete" },
                new MenuAction { MenuId = "Masters", Controller = "AuditSenders", Action = "DeleteConfirmed" },

                new MenuAction { MenuId = "Masters", Controller = "AuditRejectReasons", Action = "Index" },
                new MenuAction { MenuId = "Masters", Controller = "AuditRejectReasons", Action = "GetAll" },
                new MenuAction { MenuId = "Masters", Controller = "AuditRejectReasons", Action = "Details" },
                new MenuAction { MenuId = "Masters", Controller = "AuditRejectReasons", Action = "Create" },
                new MenuAction { MenuId = "Masters", Controller = "AuditRejectReasons", Action = "Edit" },
                new MenuAction { MenuId = "Masters", Controller = "AuditRejectReasons", Action = "Delete" },
                new MenuAction { MenuId = "Masters", Controller = "AuditRejectReasons", Action = "DeleteConfirmed" },

                new MenuAction { MenuId = "Masters", Controller = "AuditHoldReasons", Action = "Index" },
                new MenuAction { MenuId = "Masters", Controller = "AuditHoldReasons", Action = "GetAll" },
                new MenuAction { MenuId = "Masters", Controller = "AuditHoldReasons", Action = "Details" },
                new MenuAction { MenuId = "Masters", Controller = "AuditHoldReasons", Action = "Create" },
                new MenuAction { MenuId = "Masters", Controller = "AuditHoldReasons", Action = "Edit" },
                new MenuAction { MenuId = "Masters", Controller = "AuditHoldReasons", Action = "Delete" },
                new MenuAction { MenuId = "Masters", Controller = "AuditHoldReasons", Action = "DeleteConfirmed" },

                new MenuAction { MenuId = "Masters", Controller = "AuditErrorCategories", Action = "Index" },
                new MenuAction { MenuId = "Masters", Controller = "AuditErrorCategories", Action = "Details" },
                new MenuAction { MenuId = "Masters", Controller = "AuditErrorCategories", Action = "Create" },
                new MenuAction { MenuId = "Masters", Controller = "AuditErrorCategories", Action = "Edit" },
                new MenuAction { MenuId = "Masters", Controller = "AuditErrorCategories", Action = "Delete" },
                new MenuAction { MenuId = "Masters", Controller = "AuditErrorCategories", Action = "DeleteConfirmed" },

                new MenuAction { MenuId = "Masters", Controller = "AuditErrorTypes", Action = "Index" },
                new MenuAction { MenuId = "Masters", Controller = "AuditErrorTypes", Action = "Details" },
                new MenuAction { MenuId = "Masters", Controller = "AuditErrorTypes", Action = "Create" },
                new MenuAction { MenuId = "Masters", Controller = "AuditErrorTypes", Action = "Edit" },
                new MenuAction { MenuId = "Masters", Controller = "AuditErrorTypes", Action = "Delete" },
                new MenuAction { MenuId = "Masters", Controller = "AuditErrorTypes", Action = "DeleteConfirmed" },

                new MenuAction { MenuId = "Masters", Controller = "AuditChecks", Action = "Index" },
                new MenuAction { MenuId = "Masters", Controller = "AuditChecks", Action = "Details" },
                new MenuAction { MenuId = "Masters", Controller = "AuditChecks", Action = "Create" },
                new MenuAction { MenuId = "Masters", Controller = "AuditChecks", Action = "Edit" },
                new MenuAction { MenuId = "Masters", Controller = "AuditChecks", Action = "Delete" },
                new MenuAction { MenuId = "Masters", Controller = "AuditChecks", Action = "DeleteConfirmed" },

                // User Management
                new MenuAction { MenuId = "UserManagement", Controller = "USERINFOes", Action = "Index" },
                new MenuAction { MenuId = "UserManagement", Controller = "USERINFOes", Action = "Details" },
                new MenuAction { MenuId = "UserManagement", Controller = "USERINFOes", Action = "Create" },
                new MenuAction { MenuId = "UserManagement", Controller = "USERINFOes", Action = "Edit" },
                new MenuAction { MenuId = "UserManagement", Controller = "USERINFOes", Action = "Delete" },
                new MenuAction { MenuId = "UserManagement", Controller = "USERINFOes", Action = "DeleteConfirmed" }
            };
        }
    }
}
