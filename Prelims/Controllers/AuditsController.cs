using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Entity;
using System.Linq;
using System.Net;
using System.Web;
using System.Web.Mvc;
using Prelims;
using Prelims.Models;
using System.Data.Entity.Validation;
using System.IO;
using System.Web.UI;
using System.Web.UI.WebControls;
using System.ComponentModel;
using Prelims.Models.Reports;
using Prelims.Helpers;
using Newtonsoft.Json;
using System.Net.Mail;
using System.Configuration;
using System.Text;
using System.Data.OleDb;
using System.ComponentModel.Design;
using System.Drawing;
using System.Globalization;
using System.Reflection;

namespace Prelims.Controllers
{
    [Authorize(Roles = "Admin")]
    public partial class AuditsController : BaseController
    {
        private FntEntities db = new FntEntities();

        private const string regionCode = "Audits";
        private const string InternalAuditReviewPendingComment = "Internal Audit Review - Pending";

        private bool HasMarkedErrorsInJson(string orderErrorJson)
        {
            if (string.IsNullOrWhiteSpace(orderErrorJson))
                return false;

            try
            {
                var errorsList = JsonConvert.DeserializeObject<List<AuditError>>(orderErrorJson);
                if (errorsList == null || errorsList.Count == 0)
                    return false;

                return errorsList.Any(e =>
                    (e.SelectedCategory > 0 && e.SelectedType != null && e.SelectedType.Count > 0)
                    || !string.IsNullOrWhiteSpace(e.Comments));
            }
            catch
            {
                return false;
            }
        }

        private bool HasAnyErrorsOnAudit(int auditId, AuditProductionModel currentSubmission = null)
        {
            var existingRows = db.AuditErrorJsons
                .Where(x => x.AuditId == auditId && x.OrderErrorJson != null && x.OrderErrorJson != "" && x.OrderErrorJson != "[]")
                .Select(x => x.OrderErrorJson)
                .ToList();

            if (existingRows.Any(HasMarkedErrorsInJson))
                return true;

            if (currentSubmission != null
                && string.Equals(currentSubmission.AnyOrderErrors, "YES", StringComparison.OrdinalIgnoreCase)
                && HasMarkedErrorsInJson(currentSubmission.OrderErrorJson))
            {
                return true;
            }

            return false;
        }

        private int? ResolveTitleOrderIdForAudit(Audit audit, int? modelTitleOrderId = null)
        {
            if (modelTitleOrderId.HasValue && modelTitleOrderId.Value > 0)
                return modelTitleOrderId.Value;

            if (audit != null && audit.TitleOrderId.HasValue && audit.TitleOrderId.Value > 0)
                return audit.TitleOrderId.Value;

            if (audit != null && !string.IsNullOrEmpty(audit.OrderNo))
                return db.Database.SqlQuery<int?>("SELECT TOP 1 Id FROM TitleOrders WHERE OrderNo = @p0", audit.OrderNo).FirstOrDefault();

            return null;
        }

        private void MoveTitleOrderToHoldForAuditErrors(int titleOrderId, int holdByUserId, DateTime holdDateTime)
        {
            db.Database.ExecuteSqlCommand(
                @"UPDATE TitleOrders
                  SET StatusId = 3,
                      UserAssigned = NULL,
                      DateModified = @p1
                  WHERE Id = @p0
                    AND StatusId NOT IN (4, 5)",
                titleOrderId,
                DateTime.Now
            );

            db.Database.ExecuteSqlCommand(
                @"UPDATE TitleOrderTimeEntries
                  SET IsInprogress = 0,
                      EndTime = ISNULL(EndTime, @p1)
                  WHERE TitleOrderId = @p0 AND IsInprogress = 1",
                titleOrderId,
                holdDateTime
            );

            db.Database.ExecuteSqlCommand(
                @"IF NOT EXISTS (SELECT 1 FROM TitleOrderHolds WHERE TitleOrderId = @p0 AND HoldRelivedDateTime IS NULL AND Comment = @p3)
                  BEGIN
                      INSERT INTO TitleOrderHolds (TitleOrderId, TitleOrderTaskId, HoldBy, HoldDateTime, Comment)
                      SELECT @p0, TaskId, @p1, @p2, @p3
                      FROM TitleOrders
                      WHERE Id = @p0
                  END",
                titleOrderId,
                holdByUserId,
                holdDateTime,
                InternalAuditReviewPendingComment
            );
        }
        private const string AuditUiFilter = "UIFilter";
        // GET: Audits
        public ActionResult Index(int? crnId, int? taskId, int? requestTypeId, string groupName, int? pageSize)
        {
            USERINFO userInfo = (USERINFO)Session["UserInfo"];
            if (userInfo == null)
            {
                return RedirectToAction("Login", "Account");
            }

            FilterService filterService = new FilterService(db, regionCode, userInfo.USERID);

            if (!crnId.HasValue && !taskId.HasValue && !requestTypeId.HasValue)
            {
                //Try loading it from filter if any.
                var uiFilter = filterService.GetFilter(AuditUiFilter);

                if (uiFilter != null)
                {
                    AuditUiFilter AuditFilter = JsonConvert.DeserializeObject<AuditUiFilter>(uiFilter.FilterJson);

                    if (AuditFilter != null)
                    {
                        crnId = AuditFilter.CrnId;
                        taskId = AuditFilter.TaskId;
                        requestTypeId = AuditFilter.RequestTypeId;
                    }
                }
            }
            else
            {
                AuditUiFilter AuditFilterToSave = new AuditUiFilter() { CrnId = crnId, TaskId = taskId, RequestTypeId = requestTypeId };
                filterService.SaveFilter(AuditUiFilter, JsonConvert.SerializeObject(AuditFilterToSave));
            }

            var Audits = (from k in db.Audits.Include(t => t.AuditStatus)
                .Include(t => t.AuditTask)
                .Include(t => t.AuditRequestType)
                .Include(t => t.AuditSender)
                             where k.StatusId != 3 && k.StatusId != 4 && k.StatusId != 5 && !k.AuditTimeEntries.Any(x => x.IsInprogress) && k.UserAssigned == null
                              select k).AsQueryable();

           

            if (!taskId.HasValue)
            {
                Audits = Audits.Where(x => x.TaskId == 6);
            }else
            {
                Audits = Audits.Where(x => x.TaskId == taskId.Value);
            }

            // Step 2: Hide Starter Audit tasks (TaskId = 4) if Prelims Audit task is not yet completed
            if (taskId.HasValue && taskId.Value == 4)
            {
                var blockedAuditIds = db.Database.SqlQuery<int>(
                    @"SELECT a.Id FROM Audits a
                      INNER JOIN TitleOrders t ON (t.Id = a.TitleOrderId OR (a.TitleOrderId IS NULL AND t.OrderNo = a.OrderNo))
                      WHERE a.TaskId = 4 
                        AND t.StatusId != 6
                        AND (t.TaskId IN (1, 2, 7) OR (t.TaskId = 3 AND t.AuditEndTime IS NULL))").ToList();

                if (blockedAuditIds.Count > 0)
                {
                    Audits = Audits.Where(x => !blockedAuditIds.Contains(x.Id));
                }
            }
        
            else if (taskId.HasValue && taskId.Value == 5)
            {
                var blockedAuditIds = db.Database.SqlQuery<int>(
                    @"SELECT a.Id FROM Audits a
                      INNER JOIN TitleOrders t ON (t.Id = a.TitleOrderId OR (a.TitleOrderId IS NULL AND t.OrderNo = a.OrderNo))
                      WHERE a.TaskId = 5 
                        AND t.StatusId != 6
                        AND (t.TaskId IN (1, 2, 7, 3, 4) OR (t.TaskId = 5 AND t.ProofingEndTime IS NULL))").ToList();

                if (blockedAuditIds.Count > 0)
                {
                    Audits = Audits.Where(x => !blockedAuditIds.Contains(x.Id));
                }
            }

            if (requestTypeId.HasValue)
            {
                Audits = Audits.Where(x => x.RequestTypeId == requestTypeId.Value);
            }
            List<int> allowedCrnIdsForThisUser = db.CRNs.Where(x => x.IsVisibleInMainApplication == true).Select(x => x.CRNID).ToList();
            if (!string.IsNullOrEmpty(groupName))
            {
                allowedCrnIdsForThisUser = (from crn in db.CRNs
                                            where crn.GroupName == groupName
                                            select crn.CRNID).ToList();
            }

            if (crnId.HasValue)
            {
                Audits = Audits.Where(x => x.CrnId == crnId.Value);
            }else
            {
                Audits = Audits.Where(x => allowedCrnIdsForThisUser.Contains(x.CrnId));
            }

            AuditTimeEntry timeEntry = db.AuditTimeEntries.FirstOrDefault(x => x.IsInprogress && x.UserId == userInfo.USERID);

            if(timeEntry != null)
            {
                ViewBag.InprogressAuditId = timeEntry.AuditId;
            }

            ViewBag.TaskId = new SelectList(db.AuditTasks.OrderBy(x => x.SortOrder), "Id", "Name", taskId ?? 6);
            var requestTypesList = db.AuditRequestTypes.ToList()
                .Select(x => new { Id = x.Id, Name = (x.Name == "Other" || x.Name == "Others") ? "JLP" : x.Name })
                .ToList();
            ViewBag.RequestTypeId = new SelectList(requestTypesList, "Id", "Name", requestTypeId ?? 0);
            ViewBag.CrnId = new SelectList(db.CRNs.Where(x => x.CRNID > 20), "CRNID", "CRNNAME", crnId);
            ViewBag.OfficeGroups = db.CRNs.Where(x => x.IsVisibleInMainApplication == true).Select(x => x.GroupName).Distinct().ToList();
            ViewBag.Crns = db.CRNs.Where(x => x.IsVisibleInMainApplication == true).Select(x => new { x.CRNID, x.CRNNAME, x.GroupName }).ToList();
            ViewBag.GroupName = groupName;
            ViewBag.PageSize = pageSize ?? 50;

            var auditList = Audits.ToList();
            PopulateAuditTitleOrderDetails(auditList);
            auditList = auditList.OrderByDescending(x => x.IsRushOrder).ThenBy(x => x.DateCreated).ToList();

            // TotalMatchingCount reflects the filtered count matching the current search criteria
            ViewBag.TotalMatchingCount = auditList.Count;

            if (pageSize.HasValue && pageSize.Value > 0)
            {
                auditList = auditList.Take(pageSize.Value).ToList();
            }

            return View(auditList);
        }

        private bool IsAuditFLM(USERINFO userInfo)
        {
            if (userInfo == null || !userInfo.TitleOrderRoleId.HasValue) return false;
            try
            {
                string sql = @"
                    SELECT COUNT(1)
                    FROM TitleOrderRoles r
                    INNER JOIN TitleOrderRoleTasks rt ON r.Id = rt.RoleId
                    WHERE r.Id = @p0 
                      AND r.IsAllowedToViewInprogressOrders = 1 
                      AND rt.TaskId = 3";
                int count = db.Database.SqlQuery<int>(sql, userInfo.TitleOrderRoleId.Value).FirstOrDefault();
                return count > 0;
            }
            catch
            {
                var allowedRoleIds = new HashSet<int> { 4, 23, 24, 26, 28, 35, 37, 40, 42, 43, 44, 46 };
                return allowedRoleIds.Contains(userInfo.TitleOrderRoleId.Value);
            }
        }

        public bool IsManagerUser(USERINFO userInfo)
        {
            if (userInfo == null) return false;
            if (string.Equals(userInfo.USERNAME, "Admin", StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(userInfo.USERTYPE, "Admin", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(userInfo.USERTYPE, "Manager", StringComparison.OrdinalIgnoreCase)) return true;
            if (IsAuditFLM(userInfo)) return true;
            if (userInfo.TitleOrderRoleId.HasValue)
            {
                try
                {
                    string roleName = db.Database.SqlQuery<string>("SELECT Name FROM TitleOrderRoles WHERE Id = @p0", userInfo.TitleOrderRoleId.Value).FirstOrDefault();
                    if (!string.IsNullOrEmpty(roleName) && (roleName.IndexOf("Manager", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                            roleName.IndexOf("Lead", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                            roleName.IndexOf("Admin", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                            roleName.IndexOf("FLM", StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        return true;
                    }
                }
                catch { }
            }
            return false;
        }

        public ActionResult SearchOrder(string orderNo)
        {
            USERINFO userInfo = (USERINFO)Session["UserInfo"];
            ViewBag.IsAuditFLM = IsAuditFLM(userInfo);
            ViewBag.OrderNo = orderNo;

            if (string.IsNullOrEmpty(orderNo))
            {
                return View(new List<Audit>());
            }

            var policyKeys = (from k in db.Audits.Include(t => t.AuditStatus)
               .Include(t => t.AuditTask)
               .Include(t => t.AuditRequestType)
               .Include(t => t.AuditSender)
                              where k.OrderNo.Contains(orderNo)
                              select k).AsQueryable();

            return View(policyKeys);
        }

        public JsonResult CheckOrderStatus(string orderNo)
        {
            DateTime lastTwentyFourHour = DateTime.Now.AddHours(-24);
            var orderInfo = db.Audits.Any(x => x.DateCreated > lastTwentyFourHour && x.OrderNo == orderNo);

            return new JsonResult() { JsonRequestBehavior = JsonRequestBehavior.AllowGet, Data = orderInfo };
        }

        public JsonResult GetTimeElapsed()
        {
            USERINFO userInfo = (USERINFO)Session["UserInfo"];
            if (userInfo == null)
            {
                return new JsonResult() { JsonRequestBehavior = JsonRequestBehavior.AllowGet, Data = "TIMEOUT" };
            }

            AuditTimeEntry timeEntry = db.AuditTimeEntries.AsNoTracking().FirstOrDefault(x => x.IsInprogress && x.UserId == userInfo.USERID);

            string timeElapse = null;
            if (timeEntry != null)
            {
                var diff = DateTime.Now - timeEntry.StartTime;
                if (diff.TotalSeconds < 0) diff = TimeSpan.Zero;
                timeElapse = string.Format("{0:D2}:{1:D2}", (int)diff.TotalHours, diff.Minutes);
            }

            return new JsonResult() { JsonRequestBehavior = JsonRequestBehavior.AllowGet, Data = timeElapse };
        }

        // GET: Audits/Details/5
        public ActionResult Details(int? id, string orderNo = null)
        {
            if (id == null && string.IsNullOrEmpty(orderNo))
            {
                return new HttpStatusCodeResult(HttpStatusCode.BadRequest);
            }
            Audit Audit = null;
            if (id.HasValue)
            {
                Audit = db.Audits.Find(id);
            }
            else if (!string.IsNullOrEmpty(orderNo))
            {
                Audit = db.Audits.FirstOrDefault(x => x.OrderNo == orderNo);
            }
            if (Audit == null)
            {
                return HttpNotFound();
            }

            USERINFO userInfo = (USERINFO)Session["UserInfo"];
            if (userInfo == null)
            {
                return RedirectToAction("Login", "Account");
            }

            ViewBag.IsAuditFLM = IsAuditFLM(userInfo);
            ViewBag.UserInfo = userInfo;

            if (Audit.StatusId != 3 && Audit.StatusId != 4 && Audit.StatusId != 5)
            {
                var prevTasksList = db.AuditTasks.Where(x => x.SortOrder < Audit.AuditTask.SortOrder).OrderBy(x => x.SortOrder).ToList();
                var reqType = Audit.AuditRequestType ?? db.AuditRequestTypes.Find(Audit.RequestTypeId);
                string reqName = reqType != null ? (reqType.Name ?? "").Trim().ToUpperInvariant() : "";
                if (!reqName.Contains("RESALE"))
                {
                    prevTasksList = prevTasksList.Where(x => x.Id != 4).ToList();
                }
                ViewBag.PreviousTasks = prevTasksList;
            }

            ViewBag.IsInprogress = false;
            AuditTimeEntry timeEntry = db.AuditTimeEntries.FirstOrDefault(x => x.IsInprogress && x.AuditId == Audit.Id);
            if (timeEntry != null)
            {
                ViewBag.IsInprogress = true;
            }

            Audit.Errors = GetErrors(Audit.Id);
            PopulateAuditTitleOrderDetails(new List<Audit> { Audit });

            return View(Audit);
        }

        // GET: Audits/EditErrors/5
        public ActionResult EditErrors(int? id)
        {
            USERINFO userInfo = (USERINFO)Session["UserInfo"];
            if (userInfo == null)
            {
                return RedirectToAction("Login", "Account");
            }

            if (!IsAuditFLM(userInfo))
            {
                return new HttpStatusCodeResult(HttpStatusCode.Forbidden, "Access to Edit Errors is restricted to Audit FLMs only.");
            }

            if (id == null)
            {
                return new HttpStatusCodeResult(HttpStatusCode.BadRequest);
            }

            Audit audit = db.Audits
                .Include(x => x.CRN)
                .Include(x => x.AuditRequestType)
                .Include(x => x.AuditStatus)
                .Include(x => x.AuditTask)
                .FirstOrDefault(x => x.Id == id.Value);

            if (audit == null)
            {
                return HttpNotFound();
            }

            int? titleOrderId = audit.TitleOrderId;
            if (!titleOrderId.HasValue && !string.IsNullOrEmpty(audit.OrderNo))
            {
                titleOrderId = db.Database.SqlQuery<int?>("SELECT TOP 1 Id FROM TitleOrders WHERE OrderNo = @p0", audit.OrderNo).FirstOrDefault();
            }

            var titleTaskEmployees = GetTaskEmployeesFromTitleOrder(titleOrderId);
            ViewBag.TaskEmployeesJson = JsonConvert.SerializeObject(titleTaskEmployees);

            var errorCategories = db.AuditErrorCategories.Select(x => new { x.Id, x.Name }).ToList();
            ViewBag.ErrorCategoriesJson = JsonConvert.SerializeObject(errorCategories);

            var allTasks = db.AuditTasks.OrderBy(x => x.SortOrder).Select(x => new { x.Id, x.Name }).ToList();
            ViewBag.AuditTasksJson = JsonConvert.SerializeObject(allTasks);

            var currentErrors = db.AuditErrorJsons
                .Where(x => x.AuditId == audit.Id)
                .Select(x => new { x.Id, x.TaskId, x.OrderErrorJson })
                .ToList();
            ViewBag.CurrentErrorsJson = JsonConvert.SerializeObject(currentErrors);

            ViewBag.AuditId = audit.Id;
            ViewBag.OrderNo = audit.OrderNo;

            return View(audit);
        }

        // POST: Audits/SaveEditedErrors
        [HttpPost]
        public JsonResult SaveEditedErrors(SaveTaskErrorsModel model)
        {
            USERINFO userInfo = (USERINFO)Session["UserInfo"];
            if (userInfo == null)
            {
                return Json(new { success = false, message = "Session expired. Please log in again." });
            }

            if (!IsAuditFLM(userInfo))
            {
                return Json(new { success = false, message = "Access denied: Restricted to Audit FLMs only." });
            }

            if (model == null || model.AuditId <= 0)
            {
                return Json(new { success = false, message = "Invalid data provided." });
            }

            var audit = db.Audits.Find(model.AuditId);
            if (audit == null)
            {
                return Json(new { success = false, message = "Order not found." });
            }

            if (model.Tasks != null)
            {
                foreach (var taskEntry in model.Tasks)
                {
                    int taskId = taskEntry.TaskId;
                    var existingErrorJson = db.AuditErrorJsons.FirstOrDefault(x => x.AuditId == model.AuditId && x.TaskId == taskId);

                    bool hasErrors = false;
                    string cleanedJson = "[]";

                    if (taskEntry.HasErrors && !string.IsNullOrWhiteSpace(taskEntry.OrderErrorJson))
                    {
                        try
                        {
                            var errorsList = JsonConvert.DeserializeObject<List<AuditError>>(taskEntry.OrderErrorJson);
                            if (errorsList != null && errorsList.Count > 0)
                            {
                                var validErrors = errorsList.Where(e => e.SelectedCategory > 0 && e.SelectedType != null && e.SelectedType.Count > 0).ToList();
                                if (validErrors.Count > 0)
                                {
                                    hasErrors = true;
                                    cleanedJson = JsonConvert.SerializeObject(validErrors);
                                }
                            }
                        }
                        catch { }
                    }

                    if (hasErrors)
                    {
                        if (existingErrorJson != null)
                        {
                            existingErrorJson.OrderErrorJson = cleanedJson;
                        }
                        else
                        {
                            db.AuditErrorJsons.Add(new AuditErrorJson
                            {
                                AuditId = model.AuditId,
                                TaskId = taskId,
                                OrderErrorJson = cleanedJson
                            });
                        }
                    }
                    else
                    {
                        if (existingErrorJson != null)
                        {
                            db.AuditErrorJsons.Remove(existingErrorJson);
                        }
                    }
                }

                db.SaveChanges();

                // If errors were marked on a completed audit order, move corresponding TitleOrder to Hold Queue
                try
                {
                    if (audit.StatusId == 4 && HasAnyErrorsOnAudit(audit.Id))
                    {
                        int? targetTitleOrderId = ResolveTitleOrderIdForAudit(audit);
                        if (targetTitleOrderId.HasValue && targetTitleOrderId.Value > 0)
                        {
                            int? currentTitleStatus = db.Database.SqlQuery<int?>(
                                "SELECT TOP 1 StatusId FROM TitleOrders WHERE Id = @p0",
                                targetTitleOrderId.Value
                            ).FirstOrDefault();

                            if (currentTitleStatus.HasValue && (currentTitleStatus.Value == 1 || currentTitleStatus.Value == 2))
                            {
                                MoveTitleOrderToHoldForAuditErrors(targetTitleOrderId.Value, userInfo.USERID, DateTime.Now);
                            }
                        }
                    }
                }
                catch
                {
                    // Do not fail error saving if TitleOrders sync is unavailable
                }
            }

            return Json(new { success = true, message = "Errors updated successfully!" });
        }

        // GET: Audits/GetAuditErrorsData/5 or ?id=5 or ?auditId=5
        [HttpGet]
        public JsonResult GetAuditErrorsData(int? id, int? auditId)
        {
            int targetId = id ?? auditId ?? 0;
            USERINFO userInfo = (USERINFO)Session["UserInfo"];
            if (userInfo == null || !IsAuditFLM(userInfo))
            {
                return Json(new { success = false, message = "Unauthorized" }, JsonRequestBehavior.AllowGet);
            }

            var audit = db.Audits.Find(targetId);
            if (audit == null)
            {
                return Json(new { success = false, message = "Not found" }, JsonRequestBehavior.AllowGet);
            }

            int? titleOrderId = audit.TitleOrderId;
            if (!titleOrderId.HasValue && !string.IsNullOrEmpty(audit.OrderNo))
            {
                titleOrderId = db.Database.SqlQuery<int?>("SELECT TOP 1 Id FROM TitleOrders WHERE OrderNo = @p0", audit.OrderNo).FirstOrDefault();
            }

            var taskEmployees = GetTaskEmployeesFromTitleOrder(titleOrderId);
            var errorCategories = db.AuditErrorCategories.Select(x => new { x.Id, x.Name }).ToList();
            var allAuditTasks = db.AuditTasks.OrderBy(x => x.SortOrder).Select(x => new { x.Id, x.Name }).ToList();
            var existingErrorJsons = db.AuditErrorJsons.Where(x => x.AuditId == targetId).Select(x => new { x.Id, x.TaskId, x.OrderErrorJson }).ToList();

            return Json(new
            {
                success = true,
                auditId = audit.Id,
                orderNo = audit.OrderNo,
                taskEmployees = taskEmployees,
                errorCategories = errorCategories,
                auditTasks = allAuditTasks,
                existingErrors = existingErrorJsons
            }, JsonRequestBehavior.AllowGet);
        }

        // GET: Audits/Create
        public ActionResult Create()
        {
            ViewBag.StatusId = new SelectList(db.AuditStatuses, "Id", "Name");
            ViewBag.TaskId = new SelectList(db.AuditTasks.OrderBy(x => x.SortOrder), "Id", "Name");
            ViewBag.RequestTypeId = new SelectList(db.AuditRequestTypes, "Id", "Name");
            ViewBag.Senderid = new SelectList(db.AuditSenders, "Id", "Name");
            ViewBag.CrnId= new SelectList(db.CRNs.Where(x => x.IsVisibleInMainApplication == true), "CRNID", "CRNNAME");
            ViewBag.LastOrder = db.Audits.OrderByDescending(x => x.Id).FirstOrDefault();
            ViewBag.Counties = db.STATECOUNTies.Select(x => x.COUNTYNAME).ToList();

            if (TempData.ContainsKey("SuccessMessage"))
            {
                ViewBag.SuccessMessage = TempData["SuccessMessage"];
            }

            return View();
        }

        // POST: Audits/Create
        // To protect from overposting attacks, please enable the specific properties you want to bind to, for 
        // more details see http://go.microsoft.com/fwlink/?LinkId=317598.
        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult Create([Bind(Include = "Id,OrderNo,OwnerNames,PropertyAddress,APNNo,RequestTypeId,StatusId,TaskId,CrnId,SenderId,RequestedByEmailId,ClientInstructions,DateCreated,UserCreated,DateModified,UserModified,County,IsRushOrder")] Audit Audit)
        {
            if (ModelState.IsValid)
            {
                DateTime dayBefore = DateTime.Now.AddDays(-1);
                var anyOrderExists = db.Audits.Any(x => x.OrderNo == Audit.OrderNo && x.DateCreated > dayBefore);

                //if (!anyOrderExists)
                //{
                Audit.StatusId = 1;
                Audit.TaskId = 6;
                if (!Audit.DateCreated.HasValue)
                {
                    Audit.DateCreated = DateTime.Now;
                }
                db.Audits.Add(Audit);
                db.SaveChanges();
                TempData.Add("SuccessMessage", "Order Created successfully.");
                return RedirectToAction("Create");
                //}else
                //{
                //    ModelState.AddModelError(string.Empty, "Order with same order no already exists for day");
                //}
            }

            ViewBag.StatusId = new SelectList(db.AuditStatuses, "Id", "Name", Audit.StatusId);
            ViewBag.TaskId = new SelectList(db.AuditTasks.OrderBy(x => x.SortOrder), "Id", "Name", Audit.TaskId);
            ViewBag.RequestTypeId = new SelectList(db.AuditRequestTypes, "Id", "Name", Audit.RequestTypeId);
            ViewBag.Senderid = new SelectList(db.AuditSenders, "Id", "Name");
            ViewBag.CrnId = new SelectList(db.CRNs.Where(x=> x.CRNID > 20), "CRNID", "CRNNAME");
            ViewBag.Counties = db.STATECOUNTies.Select(x => x.COUNTYNAME).ToList();
            ViewBag.LastOrder = db.Audits.OrderByDescending(x => x.Id).FirstOrDefault();
            return View(Audit);
        }

        // GET: Audits/Edit/5
        public ActionResult Edit(int? id)
        {
            if (id == null)
            {
                return new HttpStatusCodeResult(HttpStatusCode.BadRequest);
            }
            Audit Audit = db.Audits.Find(id);
            if (Audit == null)
            {
                return HttpNotFound();
            }
            ViewBag.StatusId = new SelectList(db.AuditStatuses, "Id", "Name", Audit.StatusId);
            ViewBag.TaskId = new SelectList(db.AuditTasks.OrderBy(x => x.SortOrder), "Id", "Name", Audit.TaskId);
            ViewBag.RequestTypeId = new SelectList(db.AuditRequestTypes, "Id", "Name", Audit.RequestTypeId);
            ViewBag.Senderid = new SelectList(db.AuditSenders, "Id", "Name", Audit.SenderId);
            return View(Audit);
        }

        // POST: Audits/Edit/5
        // To protect from overposting attacks, please enable the specific properties you want to bind to, for 
        // more details see http://go.microsoft.com/fwlink/?LinkId=317598.
        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult Edit([Bind(Include = "Id,OrderNo,OwnerNames,PropertyAddress,APNNo,RequestTypeId,StatusId,SenderId,TaskId,RequestedByEmailId,ClientInstructions")] Audit Audit)
        {
            if (ModelState.IsValid)
            {
                db.Entry(Audit).State = EntityState.Modified;
                db.SaveChanges();
                return RedirectToAction("Index");
            }
            ViewBag.StatusId = new SelectList(db.AuditStatuses, "Id", "Name", Audit.StatusId);
            ViewBag.TaskId = new SelectList(db.AuditTasks.OrderBy(x => x.SortOrder), "Id", "Name", Audit.TaskId);
            ViewBag.RequestTypeId = new SelectList(db.AuditRequestTypes, "Id", "Name", Audit.RequestTypeId);
            ViewBag.Senderid = new SelectList(db.AuditSenders, "Id", "Name", Audit.SenderId);
            return View(Audit);
        }

        // GET: Audits/Delete/5
        public ActionResult Delete(int? id)
        {
            if (id == null)
            {
                return new HttpStatusCodeResult(HttpStatusCode.BadRequest);
            }
            Audit Audit = db.Audits.Find(id);
            if (Audit == null)
            {
                return HttpNotFound();
            }
            return View(Audit);
        }

        // POST: Audits/Delete/5
        [HttpPost, ActionName("Delete")]
        [ValidateAntiForgeryToken]
        public ActionResult DeleteConfirmed(int id)
        {
            Audit Audit = db.Audits.Find(id);
            db.Audits.Remove(Audit);
            db.SaveChanges();
            return RedirectToAction("Index");
        }

        public ActionResult Production(int? id)
        {
            if (id == null)
            {
                return new HttpStatusCodeResult(HttpStatusCode.BadRequest);
            }
            var AuditProductionModel = new AuditProductionModel();
            USERINFO userInfo = (USERINFO)Session["UserInfo"];

            if (userInfo == null)
            {
                return RedirectToAction("Login", "Account");
            }

            Audit Audit = db.Audits.Find(id);
            if (Audit == null)
            {
                return HttpNotFound();
            }

            // Step 2: Prevent locking/working on Starter Audit task (TaskId = 4) until Prelims Audit task completes
            if (Audit.TaskId == 4)
            {
                bool isBlocked = db.Database.SqlQuery<int>(
                    @"SELECT COUNT(1) FROM TitleOrders t
                      WHERE (t.Id = @p0 OR (t.OrderNo = @p1))
                        AND t.StatusId != 6
                        AND (t.TaskId IN (1, 2, 7) OR (t.TaskId = 3 AND t.AuditEndTime IS NULL))",
                    Audit.TitleOrderId ?? 0, Audit.OrderNo).FirstOrDefault() > 0;

                if (isBlocked)
                {
                    ViewBag.OrderNo = Audit.OrderNo;
                    ViewBag.Message = "This order cannot be locked or processed yet. It is waiting for the Audit task to be completed in the Prelims Tracker.";
                    return View("WaitingForPrelimsTask");
                }
            }

            else if (Audit.TaskId == 5)
            {
                bool isBlocked = db.Database.SqlQuery<int>(
                    @"SELECT COUNT(1) FROM TitleOrders t
                      WHERE (t.Id = @p0 OR (t.OrderNo = @p1))
                        AND t.StatusId != 6
                        AND (t.TaskId IN (1, 2, 7, 3, 4) OR (t.TaskId = 5 AND t.ProofingEndTime IS NULL))",
                    Audit.TitleOrderId ?? 0, Audit.OrderNo).FirstOrDefault() > 0;

                if (isBlocked)
                {
                    ViewBag.OrderNo = Audit.OrderNo;
                    ViewBag.Message = "This order cannot be locked or processed yet. It is waiting for the Proofing task to be completed in the Prelims Tracker.";
                    return View("WaitingForPrelimsTask");
                }
            }

            if (Audit.StatusId == 2)
            {
                AuditTimeEntry timeEntry = db.AuditTimeEntries.FirstOrDefault(x => x.AuditId == Audit.Id && x.IsInprogress);

                if (timeEntry != null)
                {
                    if (timeEntry.UserId != userInfo.USERID)
                    {
                        return View("AuditAlreadyInprogress");
                    }

                    AuditProductionModel.TimeEntry = timeEntry;
                    AuditProductionModel.TaxTimeEntryId = timeEntry.Id;
                }
                else
                {
                    // 1- Peding|2-Inprogress|3-Hold|4-Completed

                    AuditTimeEntry newTimeEntry = new AuditTimeEntry();
                    newTimeEntry.AuditId = Audit.Id;
                    newTimeEntry.AuditTaskId = Audit.TaskId;
                    newTimeEntry.UserId = userInfo.USERID;
                    newTimeEntry.StartTime = DateTime.Now;
                    newTimeEntry.IsInprogress = true;

                    db.AuditTimeEntries.Add(newTimeEntry);

                    db.SaveChanges();

                    AuditProductionModel.TaxTimeEntryId = newTimeEntry.Id;
                }
            }
            else if (Audit.StatusId == 1)
            {
                Audit.StatusId = 2;  // 1- Peding|2-Inprogress|3-Hold|4-Completed

                AuditTimeEntry timeEntry = new AuditTimeEntry();
                timeEntry.AuditId = Audit.Id;
                timeEntry.AuditTaskId = Audit.TaskId;
                timeEntry.UserId = userInfo.USERID;
                timeEntry.StartTime = DateTime.Now;
                timeEntry.IsInprogress = true;

                db.AuditTimeEntries.Add(timeEntry);

                db.SaveChanges();

                AuditProductionModel.TaxTimeEntryId = timeEntry.Id;
            }
            else if (Audit.StatusId == 4 || Audit.StatusId == 3)
            {
                return View("TitleOrderAlreadyCompleted");
            }

            AuditProductionModel.Checks = GetAuditChecks(Audit.OrderNo, Audit.TaskId, Audit.CrnId);
            var dictionaryOfCheckList = new Dictionary<string, string>();

            foreach (var check in db.AuditCheckValues.Where(x => x.TitleOrderId == Audit.Id))
            {
                dictionaryOfCheckList.Add(check.AuditCheckId.ToString(), check.AuditCheckValue1);
            }

            AuditProductionModel.CheckText = JsonConvert.SerializeObject(dictionaryOfCheckList);

            ViewBag.StatusId = new SelectList(db.AuditStatuses, "Id", "Name", Audit.StatusId);
            ViewBag.TaskId = new SelectList(db.AuditTasks.OrderBy(x => x.SortOrder), "Id", "Name", Audit.TaskId);
            ViewBag.RequestTypeId = new SelectList(db.AuditRequestTypes, "Id", "Name", Audit.RequestTypeId);
            ViewBag.Senderid = new SelectList(db.AuditSenders, "Id", "Name", Audit.SenderId);

            AuditProductionModel.TimeEntries = db.AuditTimeEntries.Where(x => x.AuditId == Audit.Id).Include(x => x.AuditTask).Include(x => x.USERINFO).ToList();
            AuditProductionModel.AuditUpdates = db.AuditUpdates.Where(x => x.AuditId == Audit.Id).Include(x => x.USERINFO).ToList();

            AuditProductionModel.Audit = Audit;
            AuditProductionModel.OwnerName = Audit.OwnerNames;
            AuditProductionModel.AuditId = Audit.Id;
            AuditProductionModel.IsDirectHitUploaded = Audit.CheckDirectHitUploaded ?? false;
            AuditProductionModel.AnyChangeInVesting = Audit.AnyChangeInVesting;
            AuditProductionModel.AnyUpdateOnNewGIDocs = Audit.AnyUpdateOnNewGIDocs;
            AuditProductionModel.DidYouReviewTwentyFourMonthChainOfTitle = Audit.DidYouReviewTwentyFourMonthChainOfTitle;
            AuditProductionModel.AnyPostingFoundInPIGI = Audit.AnyPostingFoundInPIGI;

            AuditProductionModel.DidYouUploadPrelimAndSPToSmartView = Audit.DidYouUploadPrelimAndSPToSmartView;
            AuditProductionModel.DidYouSendCompletionEmailToClient = Audit.DidYouSendCompletionEmailToClient;

            AuditProductionModel.AnyUpdateOnNewPIDocs = Audit.AnyUpdateOnNewPIDocs;
            AuditProductionModel.AnyUpdateOnTaxInformation = Audit.AnyUpdateOnTaxInformation;
            AuditProductionModel.EffectiveDateChanged = Audit.EffectiveDateChanged;

            AuditProductionModel.CWLTTitleOfficeName = Audit.CWLTTitleOfficeName;
            AuditProductionModel.CWLTTitleOfficerName = Audit.CWLTTitleOfficerName;

            AuditProductionModel.OwnerSearchCount = Audit.CheckOwnerSearchCount ?? 0;
            AuditProductionModel.OrderErrorJson = "[{ selectedCategory: null, selectedType: [], errorTypes: [], comments: '', isCritical: false }]";

            AuditProductionModel.AmendmentDate = Audit.AmendmentDate;

            ViewBag.CWLTTitleOfficers = db.CWTTitleOfficerNames
                                    .Select(to => new SelectListItem
                                    {
                                        Value = to.Id.ToString(),
                                        Text = to.Name,
                                        Selected = (to.Name == Audit.CWLTTitleOfficerName)
                                    })
                                    .ToList();

            ViewBag.CWLTTitleOffices = db.CWTRequestedOffices
                .Select(o => new SelectListItem
                {
                    Value = o.Id.ToString(),
                    Text = o.Name,
                    Selected = (o.Name == Audit.CWLTTitleOfficeName)
                })
                .ToList();

            int? titleOrderId = Audit.TitleOrderId;
            if (!titleOrderId.HasValue && !string.IsNullOrEmpty(Audit.OrderNo))
            {
                titleOrderId = db.Database.SqlQuery<int?>("SELECT TOP 1 Id FROM TitleOrders WHERE OrderNo = @p0", Audit.OrderNo).FirstOrDefault();
            }

            AuditProductionModel.TitleOrderId = titleOrderId;
            if (titleOrderId.HasValue && titleOrderId.Value > 0)
            {
                var titleOrderData = db.Database.SqlQuery<TitleOrderMirrorDto>(
                    "SELECT TOP 1 Id, OrderNo, SearchPackageOneDriveLink, WorkSheetJson, CrnId FROM TitleOrders WHERE Id = @p0",
                    titleOrderId.Value
                ).FirstOrDefault();

                if (titleOrderData != null)
                {
                    AuditProductionModel.SearchPackageOneDriveLink = titleOrderData.SearchPackageOneDriveLink;
                    AuditProductionModel.HasWriteupSheet = !string.IsNullOrEmpty(titleOrderData.WorkSheetJson);
                }
            }

            var taskEmployees = GetTaskEmployeesFromTitleOrder(titleOrderId);

            ViewBag.TaskEmployeesJson = JsonConvert.SerializeObject(taskEmployees);
            ViewBag.ErrorCategoriesJson = JsonConvert.SerializeObject(db.AuditErrorCategories.Select(x => new { x.Id, x.Name }).ToList());

            return View(AuditProductionModel);
        }

        [HttpPost]
        public ActionResult Production(AuditProductionModel AuditProductionModel, HttpPostedFileBase[] files)
        {
            if (AuditProductionModel == null)
            {
                return new HttpStatusCodeResult(HttpStatusCode.BadRequest);
            }

            USERINFO userInfo = (USERINFO)Session["UserInfo"];

            if (userInfo == null)
            {
                return RedirectToAction("Login", "Account");
            }

            Audit Audit = db.Audits.Find(AuditProductionModel.AuditId);
            AuditTimeEntry timeEntry = db.AuditTimeEntries.Find(AuditProductionModel.TaxTimeEntryId);

            if (timeEntry.EndTime.HasValue)
            {
                return View("TitleOrderTaskIsDone");
            }

            if (!string.IsNullOrEmpty(AuditProductionModel.CheckText))
            {
                var checksData = JsonConvert.DeserializeObject<Dictionary<string, string>>(AuditProductionModel.CheckText);

                foreach (var checkItem in checksData)
                {
                    int checkId = Convert.ToInt32(checkItem.Key);
                    var checkDbItem = db.AuditCheckValues.FirstOrDefault(x => x.TitleOrderId == Audit.Id && x.AuditCheckId == checkId);

                    if (checkDbItem != null)
                    {
                        checkDbItem.AuditCheckValue1 = checkItem.Value;
                    }
                    else
                    {
                        db.AuditCheckValues.Add(new AuditCheckValue()
                        {
                            AuditCheckId = Convert.ToInt32(checkItem.Key),
                            AuditCheckValue1 = checkItem.Value,
                            TitleOrderId = Audit.Id
                        });
                    }

                }
            }

            int previousTaskId = Audit.TaskId;
            if (Audit != null && timeEntry != null)
            {
                var lastStatusId = Audit.TaskId;
                if (Audit.TaskId == 6)
                {
                    // Task 6: Taxes -> Move to Task 1: L&V
                    Audit.TaskId = 1;
                    Audit.StatusId = 1;
                    SaveAuditFiles(Audit.Id, this.Request.Files);
                }
                else if (Audit.TaskId == 1)
                {
                    // Task 1: L&V -> Move to Task 2: PI
                    Audit.TaskId = 2;
                    Audit.StatusId = 1;
                    SaveAuditFiles(Audit.Id, this.Request.Files);
                }
                else if (Audit.TaskId == 2)
                {
                    // Task 2: PI -> Move to Task 3: GI
                    Audit.TaskId = 3;
                    Audit.StatusId = 1;
                    SaveAuditFiles(Audit.Id, this.Request.Files);
                }
                else if (Audit.TaskId == 3)
                {
                    // Task 3: GI -> Refinance and JLP orders bypass Starter Code (Task 4) and move directly to Audit Proofing (Task 5).
                    // Only Resale orders route through Starter Code (Task 4).
                    bool isResale = false;
                    var reqType = Audit.AuditRequestType ?? db.AuditRequestTypes.Find(Audit.RequestTypeId);
                    if (reqType != null && !string.IsNullOrEmpty(reqType.Name))
                    {
                        var reqName = reqType.Name.Trim().ToUpperInvariant();
                        if (reqName.Contains("RESALE"))
                        {
                            isResale = true;
                        }
                    }

                    if (isResale)
                    {
                        Audit.TaskId = 4; // Starter
                    }
                    else
                    {
                        Audit.TaskId = 5; // Audit Proofing
                    }

                    Audit.StatusId = 1;
                    SaveAuditFiles(Audit.Id, this.Request.Files);
                }
                else if (Audit.TaskId == 4)
                {
                    // Task 4: Starter -> Move to Task 5: Audit Proofing
                    Audit.TaskId = 5;
                    Audit.StatusId = 1;
                    SaveAuditFiles(Audit.Id, this.Request.Files);
                }
                else if (Audit.TaskId == 5)
                {
                    // Task 5: Audit Proofing -> Order is marked as Completed (StatusId = 4)
                    Audit.StatusId = 4;
                    Audit.UploadDateTime = DateTime.Now;
                    Audit.DateModified = DateTime.Now;
                    Audit.UserModified = userInfo.USERID;

                    SaveAuditFiles(Audit.Id, this.Request.Files);

                    // Sync corresponding TitleOrder after Audit Proofing completion:
                    // - If any Audit errors were marked, move to Hold Queue with "Internal Audit Review - Pending"
                    // - Otherwise move to Delivery Queue (TaskId = 6, StatusId = 1)
                    try
                    {
                        var auditComments = string.IsNullOrEmpty(AuditProductionModel.Updates) ? "--" : AuditProductionModel.Updates;
                        bool hasAuditErrors = HasAnyErrorsOnAudit(Audit.Id, AuditProductionModel);
                        int? resolvedTitleOrderId = ResolveTitleOrderIdForAudit(Audit, AuditProductionModel.TitleOrderId);

                        if (resolvedTitleOrderId.HasValue && resolvedTitleOrderId.Value > 0)
                        {
                            if (hasAuditErrors)
                            {
                                db.Database.ExecuteSqlCommand(
                                    @"UPDATE TitleOrders
                                      SET StatusId = 3, UserAssigned = NULL,
                                          AuditStartTime = ISNULL(AuditStartTime, @p1),
                                          AuditEndTime = ISNULL(AuditEndTime, @p2),
                                          AuditDoneBy = ISNULL(AuditDoneBy, @p3),
                                          AuditDoneByUserId = ISNULL(AuditDoneByUserId, @p4),
                                          AuditComments = CASE WHEN AuditComments IS NULL OR AuditComments = '' THEN @p5 ELSE AuditComments + ' | ' + @p5 END,
                                          DateModified = @p6
                                      WHERE Id = @p0",
                                    resolvedTitleOrderId.Value,
                                    timeEntry.StartTime,
                                    (object)(timeEntry.EndTime ?? DateTime.Now),
                                    userInfo.USERNAME,
                                    userInfo.USERID,
                                    auditComments,
                                    DateTime.Now
                                );
                                MoveTitleOrderToHoldForAuditErrors(resolvedTitleOrderId.Value, userInfo.USERID, DateTime.Now);
                            }
                            else
                            {
                                db.Database.ExecuteSqlCommand(
                                    @"UPDATE TitleOrders 
                                      SET TaskId = 6, StatusId = 1, UserAssigned = NULL,
                                          AuditStartTime = ISNULL(AuditStartTime, @p1),
                                          AuditEndTime = ISNULL(AuditEndTime, @p2),
                                          AuditDoneBy = ISNULL(AuditDoneBy, @p3),
                                          AuditDoneByUserId = ISNULL(AuditDoneByUserId, @p4),
                                          AuditComments = CASE WHEN AuditComments IS NULL OR AuditComments = '' THEN @p5 ELSE AuditComments + ' | ' + @p5 END,
                                          DateModified = @p6
                                      WHERE Id = @p0",
                                    resolvedTitleOrderId.Value,
                                    timeEntry.StartTime,
                                    (object)(timeEntry.EndTime ?? DateTime.Now),
                                    userInfo.USERNAME,
                                    userInfo.USERID,
                                    auditComments,
                                    DateTime.Now
                                );
                            }
                        }
                    }
                    catch (Exception)
                    {
                        // Ignore if TitleOrders table does not exist or order is already unlocked
                    }

                    var emailMessage = new StringBuilder();
                    emailMessage.AppendLine("Hi " + (Audit.AuditSender != null ? Audit.AuditSender.Name : "Team"));
                    emailMessage.AppendLine("");
                    if (Audit.CheckDirectHitUploaded ?? false)
                    {
                        if (Audit.AuditSender != null && Audit.AuditSender.AttachmentRequired)
                        {
                            emailMessage.AppendLine("The below SI request has been cleared, We found direct hit JG/LN.");
                            emailMessage.AppendLine("");
                            emailMessage.AppendLine("Attached are the documents for your reference.");
                        }
                        else
                        {
                            emailMessage.AppendLine("The below SI request has been cleared, We found direct hit document uploaded in the smart view.");
                        }
                    }
                    else
                    {
                        emailMessage.AppendLine("The below SI request has been cleared, there is no direct hit found.");
                    }
                    emailMessage.AppendLine("");
                    emailMessage.AppendLine("Regards,");
                    emailMessage.AppendLine("SI Clearance Team");

                    var smtpFromConfig = ConfigurationManager.AppSettings.Get("SMTP-FROMADDRESS");
                    string fromAddresss = !string.IsNullOrEmpty(smtpFromConfig) ? smtpFromConfig : string.Empty;

                    var smtpToConfig = ConfigurationManager.AppSettings.Get("SMTP-TOADDRESS");
                    string toAddresss = !string.IsNullOrEmpty(smtpToConfig) ? smtpToConfig : "ashwathjyothinagar@gmail.com";

                    List<AuditDocument> documents = new List<AuditDocument>();
                    if (Audit.AuditSender != null && Audit.AuditSender.AttachmentRequired)
                    {
                        documents = db.AuditDocuments.Where(x => x.AuditId == Audit.Id).ToList();
                    }

                    foreach (AuditDocument AuditDoc in documents)
                    {
                        if (System.IO.File.Exists(AuditDoc.DocumentPath))
                        {
                            System.IO.File.Delete(AuditDoc.DocumentPath);
                        }
                    }

                    //sendMail(toAddresss, fromAddresss, Audit.OrderNo, emailMessage.ToString(), documents);
                }

                timeEntry.IsInprogress = false;
                timeEntry.EndTime = DateTime.Now;

                
                AuditUpdate AuditUpdate = new AuditUpdate();
                AuditUpdate.AuditId = Audit.Id;
                AuditUpdate.UserId = userInfo.USERID;
                AuditUpdate.Updates = string.IsNullOrEmpty(AuditProductionModel.Updates) ? "--" : AuditProductionModel.Updates;
                AuditUpdate.AuditTaskId = lastStatusId;

                db.AuditUpdates.Add(AuditUpdate);

                Audit.CheckDirectHitUploaded = AuditProductionModel.IsDirectHitUploaded;
                Audit.UserAssigned = null;
                Audit.AnyChangeInVesting = AuditProductionModel.AnyChangeInVesting;
                Audit.AnyUpdateOnNewGIDocs = AuditProductionModel.AnyUpdateOnNewGIDocs;
                Audit.DidYouReviewTwentyFourMonthChainOfTitle = AuditProductionModel.DidYouReviewTwentyFourMonthChainOfTitle;
                Audit.AnyPostingFoundInPIGI = AuditProductionModel.AnyPostingFoundInPIGI;

                Audit.DidYouUploadPrelimAndSPToSmartView = AuditProductionModel.DidYouUploadPrelimAndSPToSmartView;
                Audit.DidYouSendCompletionEmailToClient = AuditProductionModel.DidYouSendCompletionEmailToClient;

                Audit.AnyUpdateOnNewPIDocs = AuditProductionModel.AnyUpdateOnNewPIDocs;
                Audit.AnyUpdateOnTaxInformation = AuditProductionModel.AnyUpdateOnTaxInformation;
                Audit.EffectiveDateChanged = AuditProductionModel.EffectiveDateChanged;

                Audit.CheckOwnerSearchCount = AuditProductionModel.OwnerSearchCount;
                if (!string.IsNullOrEmpty(AuditProductionModel.OwnerName))
                {
                    Audit.OwnerNames = AuditProductionModel.OwnerName;
                }

                Audit.CWLTTitleOfficeName = AuditProductionModel.CWLTTitleOfficeName;
                Audit.CWLTTitleOfficerName = AuditProductionModel.CWLTTitleOfficerName;

                Audit.AmendmentDate = AuditProductionModel.AmendmentDate;

                if (!string.IsNullOrEmpty(AuditProductionModel.OrderErrorJson) && AuditProductionModel.AnyOrderErrors == "YES")
                {
                    var orderErrorJson = db.AuditErrorJsons.FirstOrDefault(x => x.TaskId == previousTaskId && x.AuditId == Audit.Id);

                    if (orderErrorJson != null)
                    {
                        orderErrorJson.OrderErrorJson = AuditProductionModel.OrderErrorJson;
                    }
                    else
                    {
                        db.AuditErrorJsons.Add(new AuditErrorJson() { AuditId = Audit.Id, TaskId = previousTaskId, OrderErrorJson = AuditProductionModel.OrderErrorJson });
                    }

                    sendErrorEmail(Audit.Id, previousTaskId, AuditProductionModel.OrderErrorJson, timeEntry.Id);
                }

                int? targetTitleOrderId = AuditProductionModel.TitleOrderId ?? Audit.TitleOrderId;
                if (!targetTitleOrderId.HasValue && !string.IsNullOrEmpty(Audit.OrderNo))
                {
                    targetTitleOrderId = db.Database.SqlQuery<int?>("SELECT TOP 1 Id FROM TitleOrders WHERE OrderNo = @p0", Audit.OrderNo).FirstOrDefault();
                }

                if (targetTitleOrderId.HasValue && targetTitleOrderId.Value > 0)
                {
                    if (!Audit.TitleOrderId.HasValue)
                    {
                        Audit.TitleOrderId = targetTitleOrderId.Value;
                    }
                }

                var isFailded = false;
                try { 
                    db.SaveChanges();

                    if (targetTitleOrderId.HasValue && targetTitleOrderId.Value > 0 && AuditProductionModel.SearchPackageOneDriveLink != null)
                    {
                        db.Database.ExecuteSqlCommand(
                            "UPDATE TitleOrders SET SearchPackageOneDriveLink = @p0 WHERE Id = @p1",
                            AuditProductionModel.SearchPackageOneDriveLink.Trim(),
                            targetTitleOrderId.Value
                        );
                    }
                }
                catch (DbEntityValidationException dbEx)
                {
                    List<string> validationErrorList = new List<string>();
                    foreach (var validationErrors in dbEx.EntityValidationErrors)
                    {
                        foreach (var validationError in validationErrors.ValidationErrors)
                        {
                            validationErrorList.Add(string.Format("Property: {0} Error: {1}", validationError.PropertyName, validationError.ErrorMessage));
                        }
                    }
                    isFailded = true;
                    ViewBag.ValidationErrors = string.Join(",", validationErrorList);
                
                    
                }

                if (isFailded)
                {
                    AuditProductionModel.Audit = Audit;
                    AuditProductionModel.Checks = GetAuditChecks(Audit.OrderNo, Audit.TaskId, Audit.CrnId);
                    return View(AuditProductionModel);
                }

                
            }

            return RedirectToAction("Index", "Audits");
        }

        private void SaveAuditFiles(int auditId, HttpFileCollectionBase files)
        {
            if (files != null && files.Count > 0)
            {
                if (!string.IsNullOrEmpty(files[0].FileName))
                {
                    var uploadFilePath = ConfigurationManager.AppSettings.Get("UPLOAD-FILEPATH");
                    if (string.IsNullOrEmpty(uploadFilePath)) return;

                    if (!Directory.Exists(uploadFilePath))
                    {
                        Directory.CreateDirectory(uploadFilePath);
                    }

                    int fileInx = 0;
                    foreach (string requestFileName in files)
                    {
                        HttpPostedFileBase file = files[fileInx];
                        if (file != null && !string.IsNullOrEmpty(file.FileName) && file.ContentLength > 0)
                        {
                            string fileNameGuid = Guid.NewGuid().ToString();
                            string fileName = Path.Combine(uploadFilePath, fileNameGuid + Path.GetExtension(file.FileName));
                            file.SaveAs(fileName);

                            AuditDocument auditDocument = new AuditDocument();
                            auditDocument.FileName = file.FileName;
                            auditDocument.DocumentPath = fileName;
                            auditDocument.AuditId = auditId;

                            db.AuditDocuments.Add(auditDocument);
                        }
                        fileInx++;
                    }
                    db.SaveChanges();
                }
            }
        }

        public ActionResult TitleOrderTaskIsDone()
        {
            return View();
        }

        public ActionResult TitleOrderAlreadyCompleted()
        {
            return View();
        }

        public FileResult downloadDocument(int AuditId) {

            var AuditDocument = db.AuditDocuments.FirstOrDefault(x => x.AuditId == AuditId);

            return File(AuditDocument.DocumentPath, "application/pdf", Server.UrlEncode(AuditDocument.FileName));
        }

        public ActionResult ViewWriteup(int auditId)
        {
            var audit = db.Audits.Find(auditId);
            TitleOrderMirrorDto titleOrder = null;

            if (audit != null)
            {
                if (audit.TitleOrderId.HasValue && audit.TitleOrderId.Value > 0)
                {
                    titleOrder = db.Database.SqlQuery<TitleOrderMirrorDto>(
                        "SELECT TOP 1 Id, OrderNo, SearchPackageOneDriveLink, WorkSheetJson, CrnId FROM TitleOrders WHERE Id = @p0",
                        audit.TitleOrderId.Value
                    ).FirstOrDefault();
                }

                if (titleOrder == null && !string.IsNullOrEmpty(audit.OrderNo))
                {
                    titleOrder = db.Database.SqlQuery<TitleOrderMirrorDto>(
                        "SELECT TOP 1 Id, OrderNo, SearchPackageOneDriveLink, WorkSheetJson, CrnId FROM TitleOrders WHERE OrderNo = @p0",
                        audit.OrderNo
                    ).FirstOrDefault();
                }
            }
            else
            {
                // Fallback if auditId passed was titleOrderId
                titleOrder = db.Database.SqlQuery<TitleOrderMirrorDto>(
                    "SELECT TOP 1 Id, OrderNo, SearchPackageOneDriveLink, WorkSheetJson, CrnId FROM TitleOrders WHERE Id = @p0",
                    auditId
                ).FirstOrDefault();
            }

            var writeUp = new WriteUp();

            if (titleOrder != null && !string.IsNullOrEmpty(titleOrder.WorkSheetJson))
            {
                try
                {
                    writeUp = JsonConvert.DeserializeObject<WriteUp>(titleOrder.WorkSheetJson) ?? new WriteUp();
                }
                catch
                {
                    writeUp = new WriteUp();
                }

                writeUp.Apns = db.Database.SqlQuery<WriteupApn>(
                    "SELECT Id, APN AS Apn FROM TitleOrderApns WHERE TitleOrderId = @p0",
                    titleOrder.Id
                ).ToList();
                writeUp.CrnId = titleOrder.CrnId;

                var allExceptionCodes = new List<string>();

                if (writeUp.Taxs1 != null)
                {
                    foreach (var tax in writeUp.Taxs1)
                    {
                        if (!string.IsNullOrEmpty(tax.Code))
                            allExceptionCodes.Add(tax.Code);
                    }
                }

                if (writeUp.Starters1 != null)
                {
                    foreach (var starter in writeUp.Starters1)
                    {
                        if (!string.IsNullOrEmpty(starter.Code))
                            allExceptionCodes.Add(starter.Code);
                    }
                }

                if (writeUp.Pigis1 != null)
                {
                    foreach (var pigi in writeUp.Pigis1)
                    {
                        if (!string.IsNullOrEmpty(pigi.Code))
                            allExceptionCodes.Add(pigi.Code);
                    }
                }

                if (writeUp.Requirements != null)
                {
                    foreach (var requirement in writeUp.Requirements)
                    {
                        if (!string.IsNullOrEmpty(requirement.Code))
                            allExceptionCodes.Add(requirement.Code);
                    }
                }

                if (writeUp.Notes != null)
                {
                    foreach (var note in writeUp.Notes)
                    {
                        if (!string.IsNullOrEmpty(note.Code))
                            allExceptionCodes.Add(note.Code);
                    }
                }

                ViewBag.AllCodes = string.Join(",", allExceptionCodes);
            }

            return View(writeUp);
        }

        public ActionResult MoveToPreviousTask(int orderId, int taskId)
        {
            USERINFO userInfo = (USERINFO)Session["UserInfo"];
            if (userInfo == null)
            {
                return RedirectToAction("Login", "Account");
            }

            Audit audit = db.Audits.Find(orderId);
            AuditTask auditTask = db.AuditTasks.Find(taskId);

            if (audit == null || auditTask == null)
            {
                return HttpNotFound();
            }

            ViewBag.OrderNo = audit.OrderNo;
            ViewBag.TaskName = auditTask.Name;

            return View();
        }

        [HttpPost, ActionName("MoveToPreviousTask")]
        [ValidateAntiForgeryToken]
        public ActionResult MoveToPreviousTaskConfirmed(int orderId, int taskId, string OrderMovementComments)
        {
            USERINFO userInfo = (USERINFO)Session["UserInfo"];
            if (userInfo == null)
            {
                return RedirectToAction("Login", "Account");
            }

            var previousTask = db.AuditTasks.First(x => x.Id == taskId);
            var taskIds = db.AuditTasks.Where(x => x.SortOrder >= previousTask.SortOrder).Select(x => x.Id).ToList();

            Audit audit = db.Audits.Find(orderId);
            if (audit == null)
            {
                return HttpNotFound();
            }

            var auditTasks = db.AuditTasks.Select(x => new { x.Id, x.Name }).ToList();
            var currentTaskObj = auditTasks.FirstOrDefault(x => x.Id == audit.TaskId);
            var currentTaskName = currentTaskObj != null ? currentTaskObj.Name : "Unknown";
            var targetTaskName = previousTask.Name;

            string formattedComment = string.Format("[{0:yyyy-MM-dd HH:mm}] Moved from {1} to {2} by {3}: {4}",
                DateTime.Now, currentTaskName, targetTaskName, userInfo.USERNAME, OrderMovementComments ?? "");

            audit.OrderMovementComments = string.IsNullOrEmpty(audit.OrderMovementComments)
                ? formattedComment
                : audit.OrderMovementComments + Environment.NewLine + formattedComment;

            var timeEntries = db.AuditTimeEntries.Where(x => x.AuditId == orderId && taskIds.Contains(x.AuditTaskId)).ToList();
            foreach (var timeEntry in timeEntries)
            {
                db.AuditTimeEntries.Remove(timeEntry);
            }

            var updates = db.AuditUpdates.Where(x => x.AuditId == orderId && taskIds.Contains(x.AuditTaskId)).ToList();
            foreach (var update in updates)
            {
                db.AuditUpdates.Remove(update);
            }

            audit.TaskId = taskId;
            audit.StatusId = 1;
            audit.UserAssigned = null;

            db.SaveChanges();

            return RedirectToAction("Details", new { id = audit.Id });
        }

        public ActionResult Hold(int orderId)
        {
            Audit txOrder = db.Audits.Find(orderId);

            return View(txOrder);
        }

        [HttpPost]
        public ActionResult Hold(int id, string holdReason)
        {
            USERINFO userInfo = (USERINFO)Session["UserInfo"];

            if (userInfo == null)
            {
                return RedirectToAction("Login", "Account");
            }

            Audit orderInfo = db.Audits.Find(id);

            AuditHold AuditHold = new AuditHold();
            AuditHold.AuditId = orderInfo.Id;
            AuditHold.AuditTaskId = orderInfo.TaskId;
            AuditHold.HoldBy = userInfo.USERID;
            AuditHold.HoldDateTime = DateTime.Now;
            AuditHold.Comment = holdReason;

            db.AuditHolds.Add(AuditHold);

            AuditTimeEntry timeEntry = db.AuditTimeEntries.FirstOrDefault(x => x.IsInprogress && x.UserId == userInfo.USERID && x.AuditId == id);

            db.AuditTimeEntries.Remove(timeEntry);

            orderInfo.StatusId = 3;

            string holdEmailTo = !string.IsNullOrEmpty(ConfigurationManager.AppSettings.Get("HOLDEMAIL-TO")) ? ConfigurationManager.AppSettings.Get("HOLDEMAIL-TO") : "prelims@firsttitlebpo.com";
            string holdEmailFrom = !string.IsNullOrEmpty(ConfigurationManager.AppSettings.Get("HOLDEMAIL-FROM")) ? ConfigurationManager.AppSettings.Get("HOLDEMAIL-FROM") : "notifications@ftbpo.com";

            if (!string.IsNullOrEmpty(holdEmailTo) && !string.IsNullOrEmpty(holdEmailFrom))
            {
                string emailContent = string.Format("Hi,\n\nThe subject order has been put on hold for \"{0}\".\n\nPlease verify and advice.\n\nRegards,\nUser:{1}", holdReason, userInfo.FIRSTNAME + " " + userInfo.LASTNAME);
                string subject = string.Format("FNT Audit Hold  Order No: {0}, Office: {1}, Task: {2}", orderInfo.OrderNo, orderInfo.CRN.CRNNAME, orderInfo.AuditTask.Name);

                sendMail(holdEmailTo, holdEmailFrom, subject, emailContent);
            }

            db.SaveChanges();

            return RedirectToAction("Index", "Audits");
        }

        public ActionResult UnHold(int? id)
        {
            if (id == null)
            {
                return new HttpStatusCodeResult(HttpStatusCode.BadRequest);
            }

            Audit Audit = db.Audits.Find(id);
            if (Audit == null)
            {
                return HttpNotFound();
            }
            return View(Audit);
        }

        [HttpPost, ActionName("UnHold")]
        [ValidateAntiForgeryToken]
        public ActionResult UnHoldConfirmed(int id)
        {
            USERINFO userInfo = (USERINFO)Session["UserInfo"];
            if (userInfo != null)
            {
                Audit orderInfo = db.Audits.Find(id);

                AuditHold AuditHold = db.AuditHolds.Where(x => x.AuditId == id).OrderByDescending(x => x.HoldDateTime).FirstOrDefault();

                AuditHold.HoldRelievedBy = userInfo.USERID;
                AuditHold.HoldRelivedDateTime = DateTime.Now;

                orderInfo.StatusId = 2;

                db.SaveChanges();

            }

            return RedirectToAction("TaskWisePending");
        }


        public ActionResult Reject(int orderId)
        {
            Audit txOrder = db.Audits.Find(orderId);

            return View(txOrder);
        }

        [HttpPost]
        public ActionResult Reject(int id, string rejectReason)
        {
            USERINFO userInfo = (USERINFO)Session["UserInfo"];

            if (userInfo == null)
            {
                return RedirectToAction("Login", "Account");
            }

            Audit orderInfo = db.Audits.Find(id);

            AuditReject AuditReject = new AuditReject();
            AuditReject.AuditId = orderInfo.Id;
            AuditReject.RejectedBy = userInfo.USERID;
            AuditReject.RejectedDateTime = DateTime.Now;
            AuditReject.Reason = rejectReason;

            db.AuditRejects.Add(AuditReject);

            AuditTimeEntry timeEntry = db.AuditTimeEntries.FirstOrDefault(x => x.IsInprogress && x.UserId == userInfo.USERID && x.AuditId == id);

            db.AuditTimeEntries.Remove(timeEntry);

            orderInfo.StatusId = 5;

            db.SaveChanges();

            return RedirectToAction("Index", "Audits");
        }

        public ActionResult AuditAlreadyInprogress()
        {
            return View();
        }

        public ActionResult EOD()
        {
            USERINFO userInfo = (USERINFO)Session["UserInfo"];

            if (userInfo == null)
            {
                return RedirectToAction("Login", "Account");
            }

            SetOfficeFields(userInfo);

            return View();
        }

        private void SetOfficeFields(USERINFO userInfo)
        {
            ViewBag.CrnId = new SelectList(db.CRNs.Where(x => x.IsVisibleInMainApplication == true), "CRNID", "CRNDISPLAYNAME", 0);
            var offices = db.CRNs.Where(x => x.IsVisibleInMainApplication == true).ToList();
            ViewBag.Crns = offices.Select(x => new { x.CRNID, x.CRNNAME, x.GroupName }).ToList();
            ViewBag.OfficeGroups = db.CRNs.Where(x => x.IsVisibleInMainApplication == true).Select(x => x.GroupName).Distinct().ToList();
            ViewBag.GroupName = "";
        }



        public void ExportEOD(DateTime startDateTime, DateTime endDateTime, string groupName, int? crnId)
        {
            USERINFO userInfo = (USERINFO)Session["UserInfo"];

            IQueryable<Audit> Audits;

            List<int> crnIds = new List<int>();

            if (crnId > 0)
            {
                crnIds.Add(crnId.Value);
            }
            else if (!string.IsNullOrEmpty(groupName))
            {
                crnIds = (from crn in db.CRNs
                          where crn.GroupName == groupName
                          select crn.CRNID).ToList();
            }

            DateTime sDate = startDateTime;
            DateTime eDate = endDateTime.AddSeconds(59);

            if (crnIds.Count > 0)
            {
                Audits = db.Audits.Where(x => ((x.UploadDateTime >= sDate && x.UploadDateTime <= eDate) || (x.AuditTimeEntries.Any(y => y.EndTime >= sDate && y.EndTime <= eDate)) || (x.DateCreated >= sDate && x.DateCreated <= eDate)) && crnIds.Contains(x.CrnId))
                    .Include(x => x.AuditRequestType).Include(x => x.AuditStatus).Include(x => x.AuditTask).Include(x => x.AuditTimeEntries).Include(x => x.AuditSender).Include(x => x.CRN).Include(x => x.AuditUpdates);
            }
            else
            {
                Audits = db.Audits.Where(x => (x.UploadDateTime >= sDate && x.UploadDateTime <= eDate) || (x.AuditTimeEntries.Any(y => y.EndTime >= sDate && y.EndTime <= eDate)) || (x.DateCreated >= sDate && x.DateCreated <= eDate))
                    .Include(x => x.AuditRequestType).Include(x => x.AuditStatus).Include(x => x.AuditTask).Include(x => x.AuditTimeEntries).Include(x => x.AuditSender).Include(x => x.CRN).Include(x => x.AuditUpdates);
            }

            List<EodReportViewModel> listItem = new List<EodReportViewModel>();
            int serialNumer = 1;
            foreach (var Audit in Audits)
            {
                EodReportViewModel item = new EodReportViewModel();

                item.SerialNumber = serialNumer;
                item.OrderNo = Audit.OrderNo;

                if (Audit.CRN != null)
                    item.OfficeName = Audit.CRN.CRNNAME;

                if (Audit.AuditRequestType != null)
                    item.ProductType = Audit.AuditRequestType.Name;
                if (Audit.AuditSender != null)
                    item.RequestedBy = Audit.AuditSender.Name;

                item.Instruction = Audit.ClientInstructions;
                item.APNNo = Audit.APNNo;
                item.Address = Audit.PropertyAddress;
                item.County = Audit.County;

                if (Audit.DateCreated.HasValue)
                {
                    item.RecievedDateTime = Audit.DateCreated.Value.ToString("yyyy/MM/dd hh:mm tt");
                }

                if (Audit.UploadDateTime.HasValue)
                {
                    item.CompletedDateTime = Audit.UploadDateTime.Value.ToString("yyyy/MM/dd hh:mm tt");
                }

                var checkValues = db.AuditCheckValues.Where(x => x.TitleOrderId == Audit.Id).Include(x => x.AuditCheck).ToList();
                Func<string, string> getCheckVal = (sub) =>
                {
                    var cv = checkValues.FirstOrDefault(x => x.AuditCheck != null && x.AuditCheck.Name.IndexOf(sub, StringComparison.OrdinalIgnoreCase) >= 0);
                    return cv != null ? cv.AuditCheckValue1 : null;
                };

                item.EffectiveDateChanged = getCheckVal("Effective Date") ?? (Audit.EffectiveDateChanged.HasValue ? (Audit.EffectiveDateChanged.Value ? "Yes" : "No") : "Not Set");
                item.AnyChangeInVesting = getCheckVal("Vesting") ?? (Audit.AnyChangeInVesting.HasValue ? (Audit.AnyChangeInVesting.Value ? "Yes" : "No") : "Not Set");
                item.AnyUpdateOnTaxInformation = getCheckVal("Tax") ?? (Audit.AnyUpdateOnTaxInformation.HasValue ? (Audit.AnyUpdateOnTaxInformation.Value ? "Yes" : "No") : "Not Set");
                item.AnyUpdateOnNewPIDocs = getCheckVal("DOT") ?? getCheckVal("Money Matters") ?? (Audit.AnyUpdateOnNewPIDocs.HasValue ? (Audit.AnyUpdateOnNewPIDocs.Value ? "Yes" : "No") : "Not Set");
                item.AnyUpdateOnNewGIDocs = getCheckVal("GI matters") ?? getCheckVal("name search") ?? (Audit.AnyUpdateOnNewGIDocs.HasValue ? (Audit.AnyUpdateOnNewGIDocs.Value ? "Yes" : "No") : "Not Set");
                item.DidYouReviewTwentyFourMonthChainOfTitle = getCheckVal("24 month") ?? (Audit.DidYouReviewTwentyFourMonthChainOfTitle.HasValue ? (Audit.DidYouReviewTwentyFourMonthChainOfTitle.Value ? "Yes" : "No") : "Not Set");
                item.CheckFeeType = getCheckVal("Fee Type") ?? "Not Set";
                item.CheckPolicyType = getCheckVal("Policy Type") ?? "Not Set";
                item.DidYouUploadPrelimAndSPToSmartView = Audit.DidYouUploadPrelimAndSPToSmartView.HasValue ? (Audit.DidYouUploadPrelimAndSPToSmartView.Value ? "Yes" : "No") : (getCheckVal("client instructions") ?? "Not Set");
                item.DidYouSendCompletionEmailToClient = Audit.DidYouSendCompletionEmailToClient.HasValue ? (Audit.DidYouSendCompletionEmailToClient.Value ? "Yes" : "No") : (getCheckVal("Ops Team") ?? "Not Set");

                var lastUpdate = Audit.AuditUpdates.OrderByDescending(x => x.Id).FirstOrDefault();
                item.Comments = lastUpdate != null ? lastUpdate.Updates : "";

                item.CWLTTitleOfficeName = Audit.CWLTTitleOfficeName;
                item.CWLTTitleOfficerName = Audit.CWLTTitleOfficerName;

                var completedTaskInfo = Audit.AuditTimeEntries.FirstOrDefault(x => x.AuditTaskId == 5)
                                     ?? Audit.AuditTimeEntries.OrderByDescending(x => x.EndTime).FirstOrDefault();

                if (completedTaskInfo != null && completedTaskInfo.USERINFO != null)
                {
                    item.CompletedBy = completedTaskInfo.USERINFO.USERNAME;
                }

                if (Audit.AuditStatus != null)
                    item.Status = Audit.AuditStatus.Name;
                listItem.Add(item);
                serialNumer++;
            }

            Response.ClearContent();
            Response.AddHeader("content-disposition", "attachment;filename=Contact.xls");
            Response.AddHeader("Content-Type", "application/vnd.ms-excel");
            WriteHtmlTable<EodReportViewModel>(listItem, Response.Output);
            Response.End();
        }

        public JsonResult GetAllTasks()
        {
            return new JsonResult() { Data = db.AuditTasks.OrderBy(x => x.SortOrder).Select(x => new { Id = x.Id, Name = x.Name, SortOrder = x.SortOrder }).ToList(), JsonRequestBehavior = JsonRequestBehavior.AllowGet };
        }

        public ActionResult ProductionReport()
        {
            return View();
        }

        private string FormatReportDateTime(DateTime? dt)
        {
            if (!dt.HasValue) return "";
            return dt.Value.ToString("M/d/yy H:mm");
        }

        private string FormatReportTimeTaken(DateTime? start, DateTime? end)
        {
            if (!start.HasValue || !end.HasValue) return "";
            var diff = end.Value - start.Value;
            if (diff.TotalSeconds < 0) return "0:00";
            return $"{(int)diff.TotalHours}:{diff.Minutes:D2}";
        }

        private void PopulateAuditTitleOrderDetails(IEnumerable<Audit> audits)
        {
            if (audits == null) return;
            var auditList = audits.ToList();
            if (!auditList.Any()) return;

            var titleOrderIds = auditList.Where(a => a.TitleOrderId.HasValue && a.TitleOrderId.Value > 0)
                                         .Select(a => a.TitleOrderId.Value).Distinct().ToList();
            var orderNos = auditList.Where(a => !string.IsNullOrEmpty(a.OrderNo))
                                    .Select(a => a.OrderNo).Distinct().ToList();

            var byId = new Dictionary<int, TitleOrderInfoDto>();
            var byOrderNo = new Dictionary<string, TitleOrderInfoDto>(StringComparer.OrdinalIgnoreCase);

            try
            {
                for (int i = 0; i < titleOrderIds.Count; i += 500)
                {
                    var chunk = titleOrderIds.Skip(i).Take(500).ToList();
                    string idsStr = string.Join(",", chunk);
                    string sql = $"SELECT Id, OrderNo, MoreThanCodeValue, FFAssignedDate, TOT, IsRushOrder FROM TitleOrders WHERE Id IN ({idsStr})";
                    var results = db.Database.SqlQuery<TitleOrderInfoDto>(sql).ToList();
                    foreach (var r in results)
                    {
                        if (!byId.ContainsKey(r.Id)) byId[r.Id] = r;
                        if (!string.IsNullOrEmpty(r.OrderNo) && !byOrderNo.ContainsKey(r.OrderNo)) byOrderNo[r.OrderNo] = r;
                    }
                }

                var remainingOrderNos = orderNos.Where(no => !byOrderNo.ContainsKey(no)).Distinct().ToList();
                for (int i = 0; i < remainingOrderNos.Count; i += 500)
                {
                    var chunk = remainingOrderNos.Skip(i).Take(500).Select(x => "'" + x.Replace("'", "''") + "'").ToList();
                    string ordersStr = string.Join(",", chunk);
                    string sql = $"SELECT Id, OrderNo, MoreThanCodeValue, FFAssignedDate, TOT, IsRushOrder FROM TitleOrders WHERE OrderNo IN ({ordersStr})";
                    var results = db.Database.SqlQuery<TitleOrderInfoDto>(sql).ToList();
                    foreach (var r in results)
                    {
                        if (!byId.ContainsKey(r.Id)) byId[r.Id] = r;
                        if (!string.IsNullOrEmpty(r.OrderNo) && !byOrderNo.ContainsKey(r.OrderNo)) byOrderNo[r.OrderNo] = r;
                    }
                }
            }
            catch
            {
                // Suppress if TitleOrders query fails
            }

            var assignedUserIds = auditList.Where(a => a.UserAssigned.HasValue).Select(a => a.UserAssigned.Value).Distinct().ToList();
            var assignedUsersMap = assignedUserIds.Count > 0
                ? db.USERINFOes.Where(u => assignedUserIds.Contains(u.USERID)).ToDictionary(u => u.USERID, u => !string.IsNullOrEmpty(u.FULLNAME) ? u.FULLNAME : u.USERNAME)
                : new Dictionary<int, string>();

            foreach (var audit in auditList)
            {
                if (audit.UserAssigned.HasValue && string.IsNullOrEmpty(audit.UserAssignedName) && assignedUsersMap.ContainsKey(audit.UserAssigned.Value))
                {
                    audit.UserAssignedName = assignedUsersMap[audit.UserAssigned.Value];
                }

                TitleOrderInfoDto info = null;
                if (audit.TitleOrderId.HasValue && byId.TryGetValue(audit.TitleOrderId.Value, out info))
                {
                }
                else if (!string.IsNullOrEmpty(audit.OrderNo) && byOrderNo.TryGetValue(audit.OrderNo, out info))
                {
                }

                if (info != null)
                {
                    audit.MoreThanCodeValue = info.MoreThanCodeValue;
                    audit.FFAssignedDate = info.FFAssignedDate;
                    audit.TOT = info.TOT;
                    if (info.IsRushOrder.HasValue && info.IsRushOrder.Value)
                    {
                        if (!audit.IsRushOrder)
                        {
                            audit.IsRushOrder = true;
                            try
                            {
                                db.Database.ExecuteSqlCommand("UPDATE Audits SET IsRushOrder = 1 WHERE Id = @p0", audit.Id);
                            }
                            catch { }
                        }
                    }
                }

                if (audit.AuditTimeEntries != null)
                {
                    var inprogressTime = audit.AuditTimeEntries.FirstOrDefault(x => x.IsInprogress);
                    if (inprogressTime != null)
                    {
                        var diff = DateTime.Now - inprogressTime.StartTime;
                        if (diff.TotalSeconds < 0) diff = TimeSpan.Zero;
                        audit.TimeTaken = $"{(int)diff.TotalHours:D2}:{diff.Minutes:D2}";
                    }
                    else
                    {
                        var completedEntries = audit.AuditTimeEntries.Where(x => !x.IsInprogress && x.EndTime.HasValue).ToList();
                        if (completedEntries.Any())
                        {
                            var lastTask = completedEntries.OrderByDescending(x => x.EndTime).First();
                            var diff = lastTask.EndTime.Value - lastTask.StartTime;
                            if (diff.TotalSeconds < 0) diff = TimeSpan.Zero;
                            audit.TimeTaken = $"{(int)diff.TotalHours:D2}:{diff.Minutes:D2}";
                        }
                    }
                }
            }
        }

        private Tuple<Dictionary<int, TitleOrderReportDto>, Dictionary<string, TitleOrderReportDto>> GetTitleOrdersReportData(List<int> titleOrderIds, List<string> orderNos)
        {
            var byId = new Dictionary<int, TitleOrderReportDto>();
            var byOrderNo = new Dictionary<string, TitleOrderReportDto>(StringComparer.OrdinalIgnoreCase);

            try
            {
                var allIds = titleOrderIds.Distinct().ToList();
                for (int i = 0; i < allIds.Count; i += 500)
                {
                    var chunk = allIds.Skip(i).Take(500).ToList();
                    string idsStr = string.Join(",", chunk);
                    string sql = $@"
                        SELECT t.Id, t.OrderNo, t.TitleOrderProductSubTypeId, st.Name AS SubTypeName,
                               COALESCE(NULLIF(t.SearchingDoneBy, ''), uSearch.USERNAME, uSearch.FULLNAME) AS SearchingDoneBy,
                               COALESCE(NULLIF(t.ExaminingDoneBy, ''), uExam.USERNAME, uExam.FULLNAME) AS ExaminingDoneBy,
                               COALESCE(NULLIF(t.StarterCodeDoneBy, ''), uStart.USERNAME, uStart.FULLNAME) AS StarterCodeDoneBy,
                               COALESCE(NULLIF(t.AuditDoneBy, ''), uAudit.USERNAME, uAudit.FULLNAME) AS AuditDoneBy,
                               COALESCE(NULLIF(t.TypingDoneBy, ''), uType.USERNAME, uType.FULLNAME) AS TypingDoneBy,
                               COALESCE(NULLIF(t.ProofingDoneBy, ''), uProof.USERNAME, uProof.FULLNAME) AS ProofingDoneBy,
                               t.MoreThanCodeValue
                        FROM TitleOrders t
                        LEFT JOIN TitleOrderProductSubTypes st ON t.TitleOrderProductSubTypeId = st.Id
                        LEFT JOIN USERINFO uSearch ON t.SearchingDoneByUserId = uSearch.USERID
                        LEFT JOIN USERINFO uExam ON t.ExaminingDoneByUserId = uExam.USERID
                        LEFT JOIN USERINFO uStart ON t.StarterCodeDoneByUserId = uStart.USERID
                        LEFT JOIN USERINFO uAudit ON t.AuditDoneByUserId = uAudit.USERID
                        LEFT JOIN USERINFO uType ON t.TypingDoneByUserId = uType.USERID
                        LEFT JOIN USERINFO uProof ON t.ProofingDoneByUserId = uProof.USERID
                        WHERE t.Id IN ({idsStr})";
                    var results = db.Database.SqlQuery<TitleOrderReportDto>(sql).ToList();
                    foreach (var r in results)
                    {
                        if (!byId.ContainsKey(r.Id)) byId[r.Id] = r;
                        if (!string.IsNullOrEmpty(r.OrderNo) && !byOrderNo.ContainsKey(r.OrderNo)) byOrderNo[r.OrderNo] = r;
                    }
                }

                var remainingOrderNos = orderNos.Where(no => !byOrderNo.ContainsKey(no)).Distinct().ToList();
                for (int i = 0; i < remainingOrderNos.Count; i += 500)
                {
                    var chunk = remainingOrderNos.Skip(i).Take(500).Select(x => "'" + x.Replace("'", "''") + "'").ToList();
                    string ordersStr = string.Join(",", chunk);
                    string sql = $@"
                        SELECT t.Id, t.OrderNo, t.TitleOrderProductSubTypeId, st.Name AS SubTypeName,
                               COALESCE(NULLIF(t.SearchingDoneBy, ''), uSearch.USERNAME, uSearch.FULLNAME) AS SearchingDoneBy,
                               COALESCE(NULLIF(t.ExaminingDoneBy, ''), uExam.USERNAME, uExam.FULLNAME) AS ExaminingDoneBy,
                               COALESCE(NULLIF(t.StarterCodeDoneBy, ''), uStart.USERNAME, uStart.FULLNAME) AS StarterCodeDoneBy,
                               COALESCE(NULLIF(t.AuditDoneBy, ''), uAudit.USERNAME, uAudit.FULLNAME) AS AuditDoneBy,
                               COALESCE(NULLIF(t.TypingDoneBy, ''), uType.USERNAME, uType.FULLNAME) AS TypingDoneBy,
                               COALESCE(NULLIF(t.ProofingDoneBy, ''), uProof.USERNAME, uProof.FULLNAME) AS ProofingDoneBy,
                               t.MoreThanCodeValue
                        FROM TitleOrders t
                        LEFT JOIN TitleOrderProductSubTypes st ON t.TitleOrderProductSubTypeId = st.Id
                        LEFT JOIN USERINFO uSearch ON t.SearchingDoneByUserId = uSearch.USERID
                        LEFT JOIN USERINFO uExam ON t.ExaminingDoneByUserId = uExam.USERID
                        LEFT JOIN USERINFO uStart ON t.StarterCodeDoneByUserId = uStart.USERID
                        LEFT JOIN USERINFO uAudit ON t.AuditDoneByUserId = uAudit.USERID
                        LEFT JOIN USERINFO uType ON t.TypingDoneByUserId = uType.USERID
                        LEFT JOIN USERINFO uProof ON t.ProofingDoneByUserId = uProof.USERID
                        WHERE t.OrderNo IN ({ordersStr})";
                    var results = db.Database.SqlQuery<TitleOrderReportDto>(sql).ToList();
                    foreach (var r in results)
                    {
                        if (!byId.ContainsKey(r.Id)) byId[r.Id] = r;
                        if (!string.IsNullOrEmpty(r.OrderNo) && !byOrderNo.ContainsKey(r.OrderNo)) byOrderNo[r.OrderNo] = r;
                    }
                }
            }
            catch { }

            return Tuple.Create(byId, byOrderNo);
        }

        public void ExportProductionReport(int taskId, DateTime startDateTime, DateTime endDateTime)
        {
            List<ProductionReportViewModel> productionViewModels = new List<ProductionReportViewModel>();
            var Audits = db.Audits.AsQueryable();

            DateTime sDate = startDateTime;
            DateTime eDate = endDateTime.AddSeconds(59);

            if (taskId == -1)
            {
                Audits = Audits.Where(x => x.AuditTimeEntries.Any(y => ((y.StartTime >= sDate && y.StartTime <= eDate) || (y.EndTime >= sDate && y.EndTime <= eDate)) && (y.AuditTaskId == 6 || y.AuditTaskId == 1 || y.AuditTaskId == 2 || y.AuditTaskId == 3 || y.AuditTaskId == 4 || y.AuditTaskId == 5)));
            }
            else
            {
                Audits = Audits.Where(x => x.AuditTimeEntries.Any(y => ((y.StartTime >= sDate && y.StartTime <= eDate) || (y.EndTime >= sDate && y.EndTime <= eDate)) && y.AuditTaskId == taskId));
            }

            Audits = Audits
            .Include(x => x.AuditRequestType)
            .Include(x => x.AuditStatus)
            .Include(x => x.AuditTask)
            .Include(x => x.AuditTimeEntries.Select(t => t.USERINFO))
            .Include(x => x.AuditSender)
            .Include(x => x.CRN)
            .Include(x => x.AuditUpdates);

            var auditList = Audits.ToList();

            var titleOrderIds = auditList.Where(x => x.TitleOrderId.HasValue).Select(x => x.TitleOrderId.Value).Distinct().ToList();
            var orderNos = auditList.Where(x => !string.IsNullOrEmpty(x.OrderNo)).Select(x => x.OrderNo).Distinct().ToList();
            var titleOrdersData = GetTitleOrdersReportData(titleOrderIds, orderNos);
            var titleOrdersById = titleOrdersData.Item1;
            var titleOrdersByOrderNo = titleOrdersData.Item2;

            int serialNumber = 1;
            foreach (var Audit in auditList)
            {
                ProductionReportViewModel productionViewModel = new ProductionReportViewModel();
                List<AuditError> errors = GetErrors(Audit.Id);

                TitleOrderReportDto titleOrder = null;
                if (Audit.TitleOrderId.HasValue && titleOrdersById.ContainsKey(Audit.TitleOrderId.Value))
                {
                    titleOrder = titleOrdersById[Audit.TitleOrderId.Value];
                }
                else if (!string.IsNullOrEmpty(Audit.OrderNo) && titleOrdersByOrderNo.ContainsKey(Audit.OrderNo))
                {
                    titleOrder = titleOrdersByOrderNo[Audit.OrderNo];
                }

                productionViewModel.SerialNumber = serialNumber;
                productionViewModel.OrderNo = Audit.OrderNo;
                productionViewModel.OfficeName = Audit.CRN != null ? Audit.CRN.CRNNAME : "";
                productionViewModel.ProductType = Audit.AuditRequestType != null ? Audit.AuditRequestType.Name : "";
                productionViewModel.SubType = titleOrder != null ? (titleOrder.SubTypeName ?? "") : "";
                productionViewModel.Codes = titleOrder != null && titleOrder.MoreThanCodeValue.HasValue ? titleOrder.MoreThanCodeValue.Value.ToString() : "";

                if (Audit.DateCreated.HasValue)
                {
                    productionViewModel.RecievedDateTime = FormatReportDateTime(Audit.DateCreated);
                }

                // --- Prelims Tracker Tasks ---
                if (titleOrder != null)
                {
                    productionViewModel.PrelimsSearchingDoneBy = titleOrder.SearchingDoneBy ?? "";
                    productionViewModel.PrelimsExaminingDoneBy = titleOrder.ExaminingDoneBy ?? "";
                    productionViewModel.PrelimsStarterCodeDoneBy = titleOrder.StarterCodeDoneBy ?? "";
                    productionViewModel.PrelimsAuditDoneBy = titleOrder.AuditDoneBy ?? "";
                    productionViewModel.PrelimsTypingDoneBy = titleOrder.TypingDoneBy ?? "";
                    productionViewModel.PrelimsProofingDoneBy = titleOrder.ProofingDoneBy ?? "";
                }
                else
                {
                    productionViewModel.PrelimsSearchingDoneBy = "";
                    productionViewModel.PrelimsExaminingDoneBy = "";
                    productionViewModel.PrelimsStarterCodeDoneBy = "";
                    productionViewModel.PrelimsAuditDoneBy = "";
                    productionViewModel.PrelimsTypingDoneBy = "";
                    productionViewModel.PrelimsProofingDoneBy = "";
                }

                // --- Taxes Task (TaskId = 6) ---
                var taxesTaskInfo = Audit.AuditTimeEntries.FirstOrDefault(x => x.AuditTaskId == 6);
                if (taxesTaskInfo != null)
                {
                    productionViewModel.TaxesDoneBy = taxesTaskInfo.USERINFO != null ? taxesTaskInfo.USERINFO.USERNAME : "";
                    productionViewModel.TaxesStartTime = FormatReportDateTime(taxesTaskInfo.StartTime);
                    if (taxesTaskInfo.EndTime.HasValue)
                    {
                        productionViewModel.TaxesEndTime = FormatReportDateTime(taxesTaskInfo.EndTime);
                        productionViewModel.TaxesTimeTaken = FormatReportTimeTaken(taxesTaskInfo.StartTime, taxesTaskInfo.EndTime);
                    }
                }

                var taxesErrors = errors.Where(x => x.TaskId == 6 || string.Equals(x.TaskName, "Taxes", StringComparison.OrdinalIgnoreCase)).ToList();
                if (taxesErrors.Any())
                {
                    productionViewModel.TaxesErrorFound = "YES";
                    productionViewModel.TaxesErrorCategories = string.Join(", ", taxesErrors.Select(x => x.SelectedCategoryName).Where(x => !string.IsNullOrEmpty(x)).Distinct());
                    productionViewModel.TaxesErrorType = string.Join(", ", taxesErrors.SelectMany(x => (x.ErrorTypes ?? new List<AuditErrorTypeLite>()).Select(t => t.Name)).Where(x => !string.IsNullOrEmpty(x)).Distinct());
                    productionViewModel.TaxesErrorDoneBy = string.Join(", ", taxesErrors.Select(x => x.ErrorDoneBy).Where(x => !string.IsNullOrEmpty(x)).Distinct());
                    productionViewModel.TaxesErrorComments = string.Join("; ", taxesErrors.Select(x => x.Comments).Where(x => !string.IsNullOrEmpty(x)).Distinct());
                }
                else
                {
                    productionViewModel.TaxesErrorFound = (taxesTaskInfo != null) ? "NO" : "";
                    productionViewModel.TaxesErrorCategories = "";
                    productionViewModel.TaxesErrorType = "";
                    productionViewModel.TaxesErrorDoneBy = "";
                    productionViewModel.TaxesErrorComments = "";
                }

                // --- L&V Task (TaskId = 1) ---
                var lvTaskInfo = Audit.AuditTimeEntries.FirstOrDefault(x => x.AuditTaskId == 1);
                if (lvTaskInfo != null)
                {
                    productionViewModel.LVDoneBy = lvTaskInfo.USERINFO != null ? lvTaskInfo.USERINFO.USERNAME : "";
                    productionViewModel.LVStartTime = FormatReportDateTime(lvTaskInfo.StartTime);
                    if (lvTaskInfo.EndTime.HasValue)
                    {
                        productionViewModel.LVEndTime = FormatReportDateTime(lvTaskInfo.EndTime);
                        productionViewModel.LVTimeTaken = FormatReportTimeTaken(lvTaskInfo.StartTime, lvTaskInfo.EndTime);
                    }
                }

                var lvErrors = errors.Where(x => x.TaskId == 1 || string.Equals(x.TaskName, "L&V", StringComparison.OrdinalIgnoreCase)).ToList();
                if (lvErrors.Any())
                {
                    productionViewModel.LVErrorFound = "YES";
                    productionViewModel.LVErrorCategories = string.Join(", ", lvErrors.Select(x => x.SelectedCategoryName).Where(x => !string.IsNullOrEmpty(x)).Distinct());
                    productionViewModel.LVErrorType = string.Join(", ", lvErrors.SelectMany(x => (x.ErrorTypes ?? new List<AuditErrorTypeLite>()).Select(t => t.Name)).Where(x => !string.IsNullOrEmpty(x)).Distinct());
                    productionViewModel.LVErrorDoneBy = string.Join(", ", lvErrors.Select(x => x.ErrorDoneBy).Where(x => !string.IsNullOrEmpty(x)).Distinct());
                    productionViewModel.LVErrorComments = string.Join("; ", lvErrors.Select(x => x.Comments).Where(x => !string.IsNullOrEmpty(x)).Distinct());
                }
                else
                {
                    productionViewModel.LVErrorFound = (lvTaskInfo != null) ? "NO" : "";
                    productionViewModel.LVErrorCategories = "";
                    productionViewModel.LVErrorType = "";
                    productionViewModel.LVErrorDoneBy = "";
                    productionViewModel.LVErrorComments = "";
                }

                // --- PI Task (TaskId = 2) ---
                var piTaskInfo = Audit.AuditTimeEntries.FirstOrDefault(x => x.AuditTaskId == 2);
                if (piTaskInfo != null)
                {
                    productionViewModel.PIDoneBy = piTaskInfo.USERINFO != null ? piTaskInfo.USERINFO.USERNAME : "";
                    productionViewModel.PIStartTime = FormatReportDateTime(piTaskInfo.StartTime);
                    if (piTaskInfo.EndTime.HasValue)
                    {
                        productionViewModel.PIEndTime = FormatReportDateTime(piTaskInfo.EndTime);
                        productionViewModel.PITimeTaken = FormatReportTimeTaken(piTaskInfo.StartTime, piTaskInfo.EndTime);
                    }
                }

                var piErrors = errors.Where(x => x.TaskId == 2 || string.Equals(x.TaskName, "PI", StringComparison.OrdinalIgnoreCase)).ToList();
                if (piErrors.Any())
                {
                    productionViewModel.PIErrorFound = "YES";
                    productionViewModel.PIErrorCategories = string.Join(", ", piErrors.Select(x => x.SelectedCategoryName).Where(x => !string.IsNullOrEmpty(x)).Distinct());
                    productionViewModel.PIErrorType = string.Join(", ", piErrors.SelectMany(x => (x.ErrorTypes ?? new List<AuditErrorTypeLite>()).Select(t => t.Name)).Where(x => !string.IsNullOrEmpty(x)).Distinct());
                    productionViewModel.PIErrorDoneBy = string.Join(", ", piErrors.Select(x => x.ErrorDoneBy).Where(x => !string.IsNullOrEmpty(x)).Distinct());
                    productionViewModel.PIErrorComments = string.Join("; ", piErrors.Select(x => x.Comments).Where(x => !string.IsNullOrEmpty(x)).Distinct());
                }
                else
                {
                    productionViewModel.PIErrorFound = (piTaskInfo != null) ? "NO" : "";
                    productionViewModel.PIErrorCategories = "";
                    productionViewModel.PIErrorType = "";
                    productionViewModel.PIErrorDoneBy = "";
                    productionViewModel.PIErrorComments = "";
                }

                // --- GI Task (TaskId = 3) ---
                var giTaskInfo = Audit.AuditTimeEntries.FirstOrDefault(x => x.AuditTaskId == 3);
                if (giTaskInfo != null)
                {
                    productionViewModel.GIDoneBy = giTaskInfo.USERINFO != null ? giTaskInfo.USERINFO.USERNAME : "";
                    productionViewModel.GIStartTime = FormatReportDateTime(giTaskInfo.StartTime);
                    if (giTaskInfo.EndTime.HasValue)
                    {
                        productionViewModel.GIEndTime = FormatReportDateTime(giTaskInfo.EndTime);
                        productionViewModel.GITimeTaken = FormatReportTimeTaken(giTaskInfo.StartTime, giTaskInfo.EndTime);
                    }
                }

                var giErrors = errors.Where(x => x.TaskId == 3 || string.Equals(x.TaskName, "GI", StringComparison.OrdinalIgnoreCase)).ToList();
                if (giErrors.Any())
                {
                    productionViewModel.GIErrorFound = "YES";
                    productionViewModel.GIErrorCategories = string.Join(", ", giErrors.Select(x => x.SelectedCategoryName).Where(x => !string.IsNullOrEmpty(x)).Distinct());
                    productionViewModel.GIErrorType = string.Join(", ", giErrors.SelectMany(x => (x.ErrorTypes ?? new List<AuditErrorTypeLite>()).Select(t => t.Name)).Where(x => !string.IsNullOrEmpty(x)).Distinct());
                    productionViewModel.GIErrorDoneBy = string.Join(", ", giErrors.Select(x => x.ErrorDoneBy).Where(x => !string.IsNullOrEmpty(x)).Distinct());
                    productionViewModel.GIErrorComments = string.Join("; ", giErrors.Select(x => x.Comments).Where(x => !string.IsNullOrEmpty(x)).Distinct());
                }
                else
                {
                    productionViewModel.GIErrorFound = (giTaskInfo != null) ? "NO" : "";
                    productionViewModel.GIErrorCategories = "";
                    productionViewModel.GIErrorType = "";
                    productionViewModel.GIErrorDoneBy = "";
                    productionViewModel.GIErrorComments = "";
                }

                // --- Starter Code Task (TaskId = 4) ---
                var starterTaskInfo = Audit.AuditTimeEntries.FirstOrDefault(x => x.AuditTaskId == 4);
                if (starterTaskInfo != null)
                {
                    productionViewModel.AuditStarterCodeDoneBy = starterTaskInfo.USERINFO != null ? starterTaskInfo.USERINFO.USERNAME : "";
                    productionViewModel.StarterCodeStartTime = FormatReportDateTime(starterTaskInfo.StartTime);
                    if (starterTaskInfo.EndTime.HasValue)
                    {
                        productionViewModel.StarterCodeEndTime = FormatReportDateTime(starterTaskInfo.EndTime);
                        productionViewModel.StarterCodeTimeTaken = FormatReportTimeTaken(starterTaskInfo.StartTime, starterTaskInfo.EndTime);
                    }
                }

                var starterErrors = errors.Where(x => x.TaskId == 4 || string.Equals(x.TaskName, "Starter", StringComparison.OrdinalIgnoreCase)).ToList();
                if (starterErrors.Any())
                {
                    productionViewModel.StarterCodeErrorFound = "YES";
                    productionViewModel.StarterCodeErrorCategories = string.Join(", ", starterErrors.Select(x => x.SelectedCategoryName).Where(x => !string.IsNullOrEmpty(x)).Distinct());
                    productionViewModel.StarterCodeErrorType = string.Join(", ", starterErrors.SelectMany(x => (x.ErrorTypes ?? new List<AuditErrorTypeLite>()).Select(t => t.Name)).Where(x => !string.IsNullOrEmpty(x)).Distinct());
                    productionViewModel.StarterCodeErrorDoneBy = string.Join(", ", starterErrors.Select(x => x.ErrorDoneBy).Where(x => !string.IsNullOrEmpty(x)).Distinct());
                    productionViewModel.StarterCodeErrorComments = string.Join("; ", starterErrors.Select(x => x.Comments).Where(x => !string.IsNullOrEmpty(x)).Distinct());
                }
                else
                {
                    productionViewModel.StarterCodeErrorFound = (starterTaskInfo != null) ? "NO" : "";
                    productionViewModel.StarterCodeErrorCategories = "";
                    productionViewModel.StarterCodeErrorType = "";
                    productionViewModel.StarterCodeErrorDoneBy = "";
                    productionViewModel.StarterCodeErrorComments = "";
                }

                var auditProofingTaskInfo = Audit.AuditTimeEntries.FirstOrDefault(x => x.AuditTaskId == 5);
                if (auditProofingTaskInfo != null)
                {
                    productionViewModel.AuditProofingDoneBy = auditProofingTaskInfo.USERINFO != null ? auditProofingTaskInfo.USERINFO.USERNAME : "";
                    productionViewModel.AuditProofingStartTime = FormatReportDateTime(auditProofingTaskInfo.StartTime);
                    if (auditProofingTaskInfo.EndTime.HasValue)
                    {
                        productionViewModel.AuditProofingEndTime = FormatReportDateTime(auditProofingTaskInfo.EndTime);
                        productionViewModel.AuditProofingTimeTaken = FormatReportTimeTaken(auditProofingTaskInfo.StartTime, auditProofingTaskInfo.EndTime);
                    }
                }

                var auditProofingErrors = errors.Where(x => x.TaskId == 5 || string.Equals(x.TaskName, "Audit Proofing", StringComparison.OrdinalIgnoreCase)).ToList();
                if (auditProofingErrors.Any())
                {
                    productionViewModel.AuditProofingErrorFound = "YES";
                    productionViewModel.AuditProofingErrorCategories = string.Join(", ", auditProofingErrors.Select(x => x.SelectedCategoryName).Where(x => !string.IsNullOrEmpty(x)).Distinct());
                    productionViewModel.AuditProofingErrorType = string.Join(", ", auditProofingErrors.SelectMany(x => (x.ErrorTypes ?? new List<AuditErrorTypeLite>()).Select(t => t.Name)).Where(x => !string.IsNullOrEmpty(x)).Distinct());
                    productionViewModel.AuditProofingErrorDoneBy = string.Join(", ", auditProofingErrors.Select(x => x.ErrorDoneBy).Where(x => !string.IsNullOrEmpty(x)).Distinct());
                    productionViewModel.AuditProofingErrorComments = string.Join("; ", auditProofingErrors.Select(x => x.Comments).Where(x => !string.IsNullOrEmpty(x)).Distinct());
                }
                else
                {
                    productionViewModel.AuditProofingErrorFound = (auditProofingTaskInfo != null) ? "NO" : "";
                    productionViewModel.AuditProofingErrorCategories = "";
                    productionViewModel.AuditProofingErrorType = "";
                    productionViewModel.AuditProofingErrorDoneBy = "";
                    productionViewModel.AuditProofingErrorComments = "";
                }

                productionViewModels.Add(productionViewModel);
                serialNumber++;
            }

            Response.ClearContent();
            Response.AddHeader("content-disposition", "attachment;filename=Production.xls");
            Response.AddHeader("Content-Type", "application/vnd.ms-excel");
            WriteHtmlTable<ProductionReportViewModel>(productionViewModels, Response.Output);
            Response.End();
        }

        public ActionResult TaskWisePending()
        {
            List<TaskWisePendingReportViewModel> listItemToReturn = new List<TaskWisePendingReportViewModel>();
            var listOfCrn = db.CRNs.Where(x => x.IsVisibleInMainApplication == true).ToList();

            // Exclude orders that are blocked waiting for Prelims tasks
            List<int> blockedAuditIds = new List<int>();
            try
            {
                blockedAuditIds = db.Database.SqlQuery<int>(
                    @"SELECT a.Id FROM Audits a
                      INNER JOIN TitleOrders t ON (t.Id = a.TitleOrderId OR (a.TitleOrderId IS NULL AND t.OrderNo = a.OrderNo))
                      WHERE a.StatusId NOT IN (4, 5)
                        AND ((a.TaskId = 4 AND t.StatusId != 6 AND (t.TaskId IN (1, 2, 7) OR (t.TaskId = 3 AND t.AuditEndTime IS NULL)))
                          OR (a.TaskId = 5 AND t.StatusId != 6 AND (t.TaskId IN (1, 2, 7, 3, 4) OR (t.TaskId = 5 AND t.ProofingEndTime IS NULL))))").ToList();
            }
            catch { }

            foreach(var crnItem in listOfCrn)
            {
                TaskWisePendingReportViewModel taskPendingReportViewModel = new TaskWisePendingReportViewModel();

                taskPendingReportViewModel.OfficeName = crnItem.CRNNAME;
                taskPendingReportViewModel.GroupName = string.IsNullOrWhiteSpace(crnItem.GroupName) ? "Other" : crnItem.GroupName;
                taskPendingReportViewModel.CrnId = crnItem.CRNID;
                taskPendingReportViewModel.TaxesCount = db.Audits.Count(x => x.StatusId != 4 && x.StatusId != 5 && x.StatusId != 3 && x.CrnId == crnItem.CRNID && x.TaskId == 6);
                taskPendingReportViewModel.LVCount = db.Audits.Count(x => x.StatusId != 4 && x.StatusId != 5 && x.StatusId != 3 && x.CrnId == crnItem.CRNID && x.TaskId == 1);

                taskPendingReportViewModel.PICount = db.Audits.Count(x => x.StatusId != 4 && x.StatusId != 5 && x.StatusId != 3 && x.CrnId == crnItem.CRNID && x.TaskId == 2);
                taskPendingReportViewModel.GICount = db.Audits.Count(x => x.StatusId != 4 && x.StatusId != 5 && x.StatusId != 3 && x.CrnId == crnItem.CRNID && x.TaskId == 3);
                taskPendingReportViewModel.StarterCount = db.Audits.Count(x => x.StatusId != 4 && x.StatusId != 5 && x.StatusId != 3 && x.CrnId == crnItem.CRNID && x.TaskId == 4 && (!blockedAuditIds.Contains(x.Id)));
                taskPendingReportViewModel.NotesCount = db.Audits.Count(x => x.StatusId != 4 && x.StatusId != 5 && x.StatusId != 3 && x.CrnId == crnItem.CRNID && x.TaskId == 5 && (!blockedAuditIds.Contains(x.Id)));
                taskPendingReportViewModel.HoldCount = db.Audits.Count(x => x.StatusId != 4 && x.StatusId != 5 && x.CrnId == crnItem.CRNID && x.StatusId == 3);
                taskPendingReportViewModel.Total = taskPendingReportViewModel.TaxesCount + taskPendingReportViewModel.LVCount + taskPendingReportViewModel.PICount + taskPendingReportViewModel.GICount + taskPendingReportViewModel.StarterCount + taskPendingReportViewModel.NotesCount + taskPendingReportViewModel.HoldCount;

                listItemToReturn.Add(taskPendingReportViewModel);
            }

            return View(listItemToReturn);
        }

        public ActionResult TaskWisePendingDetail(int? taskId, int? crnId, bool? showHold, bool? showCrnTotal, string crnGroupName)
        {
            var Audits = db.Audits.Where(x => x.StatusId != 4 && x.StatusId != 5 );

            // Exclude orders that are blocked waiting for Prelims tasks
            try
            {
                var blockedAuditIds = db.Database.SqlQuery<int>(
                    @"SELECT a.Id FROM Audits a
                      INNER JOIN TitleOrders t ON (t.Id = a.TitleOrderId OR (a.TitleOrderId IS NULL AND t.OrderNo = a.OrderNo))
                      WHERE a.StatusId NOT IN (4, 5)
                        AND ((a.TaskId = 4 AND t.StatusId != 6 AND (t.TaskId IN (1, 2, 7) OR (t.TaskId = 3 AND t.AuditEndTime IS NULL)))
                          OR (a.TaskId = 5 AND t.StatusId != 6 AND (t.TaskId IN (1, 2, 7, 3, 4) OR (t.TaskId = 5 AND t.ProofingEndTime IS NULL))))").ToList();

                if (blockedAuditIds.Count > 0)
                {
                    Audits = Audits.Where(x => !blockedAuditIds.Contains(x.Id));
                }
            }
            catch { }

            if (taskId.HasValue)
            {
                Audits = Audits.Where(x => x.TaskId == taskId.Value);
            }

            if (crnId.HasValue)
            {
                Audits = Audits.Where(x => x.CrnId == crnId.Value);
            }

            if (!string.IsNullOrEmpty(crnGroupName))
            {
                var crnIds = db.CRNs.Where(x => x.IsVisibleInMainApplication == true && x.GroupName == crnGroupName).Select(x => x.CRNID).ToList();

                Audits = Audits.Where(x => crnIds.Contains(x.CrnId));
            }

            if (showHold.HasValue && !showCrnTotal.HasValue)
            {
                Audits = db.Audits.Where(x => x.StatusId != 4 && x.StatusId != 5 && x.StatusId == 3);

                if (crnId.HasValue)
                {
                    Audits = Audits.Where(x => x.CrnId == crnId.Value);
                }
            }
            
            if(!showHold.HasValue && (taskId.HasValue || crnId.HasValue))
            {
                Audits = Audits.Where(x => x.StatusId != 3);
            }

            Audits = Audits.Include(x => x.CRN).Include(x => x.AuditRequestType).Include(x => x.AuditTimeEntries).Include(x => x.AuditHolds);
            TaskWisePendingReportDetailViewModel viewModel = new TaskWisePendingReportDetailViewModel();

            viewModel.Audits = Audits.ToList();
            PopulateAuditTitleOrderDetails(viewModel.Audits);
            viewModel.Audits = viewModel.Audits
                .OrderByDescending(x => x.IsRushOrder)
                .ThenBy(x => x.DateCreated)
                .ToList();
            viewModel.IsHoldOrders = showHold ?? false;

            if (showCrnTotal.HasValue && showCrnTotal.Value)
            {
                viewModel.IsHoldOrders = false;
            }

            return View(viewModel);
        }

        public ActionResult HoldOrders()
        {
            List<HoldOrderReportViewModel> viewModel = new List<HoldOrderReportViewModel>();

            var groupByCrn = (from k in db.Audits.Where(x => x.StatusId == 3 && x.StatusId != 4 && x.StatusId != 5)
                              group k by k.CrnId into grp
                              select new { key = grp.Key, Count = grp.Count() }).ToList();

            foreach (var crn in db.CRNs.Where(x => x.IsVisibleInMainApplication == true))
            {
                var grpItem = groupByCrn.FirstOrDefault(x => x.key == crn.CRNID);
                HoldOrderReportViewModel holdOrder = new HoldOrderReportViewModel();
                holdOrder.CrnId = crn.CRNID;
                holdOrder.OfficeName = crn.CRNNAME;

                if (grpItem != null)
                {
                    holdOrder.Count = grpItem.Count;
                }
                else
                {
                    holdOrder.Count = 0;
                }
                viewModel.Add(holdOrder);
            }

            return View(viewModel);
        }

        public ActionResult HoldOrderDetails(int? crnId)
        {
            var Audits = db.Audits.Where(x => x.StatusId == 3);

            if (crnId.HasValue)
            {
                Audits = Audits.Where(x => x.CrnId == crnId.Value);
            }
            Audits = Audits.Include(x => x.CRN).Include(x => x.AuditRequestType).Include(x => x.AuditTask).Include(y => y.AuditHolds);
            var holdList = Audits.ToList();
            PopulateAuditTitleOrderDetails(holdList);
            return View(holdList);
        }

        public ActionResult RejectedOrders()
        {
            return View();
        }

        public JsonResult GetRejectedOrders(DateTime? startDateTime, DateTime? endDateTime)
        {
            var Audits = db.Audits.Where(x => x.StatusId == 5 && x.AuditRejects.Any(y => y.RejectedDateTime > startDateTime && y.RejectedDateTime < endDateTime))
                 .Include(x => x.AuditRequestType)
                 .Include(x => x.AuditStatus)
                 .Include(x => x.AuditTask)
                 .Include(x => x.AuditRejects)
                 .Include(x => x.AuditSender)
                 .Include(x => x.CRN);

            List<RejectOrderInfo> rejectOrders = new List<RejectOrderInfo>();
            int serialNumber = 1;
            foreach (var rejectedOrder in Audits)
            {
                RejectOrderInfo rejOrderInfo = new RejectOrderInfo();
                rejOrderInfo.OfficeName = rejectedOrder.CRN.CRNNAME;
                rejOrderInfo.OrderNo = rejectedOrder.OrderNo;
                rejOrderInfo.SerialNumber = serialNumber;
                rejOrderInfo.OrderType = rejectedOrder.AuditRequestType.Name;
                rejOrderInfo.RecievedDateTime = rejectedOrder.DateCreated.ToString();


                var rejectedOrderInfo = rejectedOrder.AuditRejects.FirstOrDefault();

                if (rejectedOrderInfo != null) {
                    rejOrderInfo.RejectedBy = rejectedOrderInfo.USERINFO.USERNAME;
                    rejOrderInfo.RejectedDateTime = rejectedOrderInfo.RejectedDateTime.ToString();
                    rejOrderInfo.Reason = rejectedOrderInfo.Reason;
                }

                rejectOrders.Add(rejOrderInfo);

                serialNumber++;
            }
            

            return new JsonResult() { Data = rejectOrders, JsonRequestBehavior = JsonRequestBehavior.AllowGet };
        }

        public ActionResult OrderCompleted()
        {
            return View();
        }

        public JsonResult GetCompletedOrders(DateTime? startDateTime, DateTime? endDateTime)
        {
            DateTime sDate = startDateTime ?? DateTime.Today;
            DateTime eDate = (endDateTime ?? DateTime.Today.AddDays(1)).Date.AddDays(1).AddSeconds(-1);
            if (endDateTime.HasValue && endDateTime.Value.TimeOfDay.TotalSeconds > 0)
            {
                eDate = endDateTime.Value.AddSeconds(59);
            }

            var Audits = db.Audits.Where(x => x.StatusId == 4 && ((x.UploadDateTime >= sDate && x.UploadDateTime <= eDate) || (x.DateCreated >= sDate && x.DateCreated <= eDate)))
                 .Include(x => x.AuditRequestType)
                 .Include(x => x.AuditStatus)
                 .Include(x => x.AuditTask)
                 .Include(x => x.AuditTimeEntries)
                 .Include(x => x.AuditSender)
                 .Include(x => x.CRN);

            List<OrderCompletedInfo> completedOrders = new List<OrderCompletedInfo>();
            int serialNumber = 1;
            foreach (var completedOrder in Audits)
            {
                OrderCompletedInfo completeOrderInfo = new OrderCompletedInfo();
                completeOrderInfo.OfficeName = completedOrder.CRN != null ? completedOrder.CRN.CRNNAME : "";
                completeOrderInfo.OrderNo = completedOrder.OrderNo;
                completeOrderInfo.SerialNumber = serialNumber;
                completeOrderInfo.RecievedDateTime = completedOrder.DateCreated.HasValue ? completedOrder.DateCreated.Value.ToString("yyyy/MM/dd hh:mm tt") : "";
                completeOrderInfo.OrderType = completedOrder.AuditRequestType != null ? completedOrder.AuditRequestType.Name : "";

                var completedOrderInfo = completedOrder.AuditTimeEntries.FirstOrDefault(x => x.AuditTaskId == 5)
                                      ?? completedOrder.AuditTimeEntries.OrderByDescending(x => x.EndTime).FirstOrDefault();

                if (completedOrderInfo != null && completedOrderInfo.USERINFO != null)
                {
                    completeOrderInfo.UploadedBy = completedOrderInfo.USERINFO.USERNAME;
                }
                completeOrderInfo.UploadDateTime = completedOrder.UploadDateTime.HasValue
                    ? completedOrder.UploadDateTime.Value.ToString("yyyy/MM/dd hh:mm tt")
                    : (completedOrderInfo != null && completedOrderInfo.EndTime.HasValue ? completedOrderInfo.EndTime.Value.ToString("yyyy/MM/dd hh:mm tt") : "");

                completedOrders.Add(completeOrderInfo);

                serialNumber++;
            }

            return new JsonResult() { Data = completedOrders, JsonRequestBehavior = JsonRequestBehavior.AllowGet };
        }


        public void ExportListFromTable()
        {
            
        }


        public void WriteHtmlTable<T>(IEnumerable<T> data, TextWriter output)
        {
            // Writes markup characters and text to an ASP.NET server control output stream.
            using (StringWriter sw = new StringWriter())
            {
                using (HtmlTextWriter htw = new HtmlTextWriter(sw))
                {
                    // Create a form to contain the List
                    Table table = new Table();
                    TableRow row = new TableRow();
                    PropertyDescriptorCollection props = TypeDescriptor.GetProperties(typeof(T));

                    // Create header row
                    foreach (PropertyDescriptor prop in props)
                    {
                        TableHeaderCell hcell = new TableHeaderCell();
                        hcell.Text = prop.DisplayName;
                        hcell.BackColor = System.Drawing.Color.Yellow;
                        hcell.BorderStyle = BorderStyle.Solid;
                        hcell.BorderColor = System.Drawing.Color.LightGray;
                        hcell.Width = 150;

                        row.Cells.Add(hcell);
                    }
                    table.Rows.Add(row);

                    // Add each data item to the table
                    foreach (T item in data)
                    {
                        row = new TableRow();
                        foreach (PropertyDescriptor prop in props)
                        {
                            TableCell cell = new TableCell();

                            if (prop.Name == "AuditErrors")
                            {
                                var errors = (IEnumerable<AuditError>)prop.GetValue(item);

                                if (errors != null && errors.Any())
                                {
                                    // Render errors as an inner table
                                    Table errorsTable = new Table();

                                    //TableRow headerRow = new TableRow();
                                    //TableHeaderCell categoryCell = new TableHeaderCell();
                                    //categoryCell.BorderStyle = BorderStyle.Solid;
                                    //categoryCell.Text = "Category";
                                    //categoryCell.BorderColor = System.Drawing.Color.LightGray;
                                    //headerRow.Cells.Add(categoryCell);

                                    //TableHeaderCell errorTypesHeaderCell = new TableHeaderCell();
                                    //errorTypesHeaderCell.BorderStyle = BorderStyle.Solid;
                                    //errorTypesHeaderCell.Text = "Error Types";
                                    //errorTypesHeaderCell.BorderColor = System.Drawing.Color.LightGray;
                                    //headerRow.Cells.Add(errorTypesHeaderCell);

                                    //TableHeaderCell commentsCell = new TableHeaderCell();
                                    //commentsCell.BorderStyle = BorderStyle.Solid;
                                    //commentsCell.Text = "Comments";
                                    //commentsCell.BorderColor = System.Drawing.Color.LightGray;
                                    //headerRow.Cells.Add(commentsCell);

                                    //errorsTable.Rows.Add(headerRow);

                                    foreach (var error in errors)
                                    {
                                        TableRow errorRow = new TableRow();
                                        TableCell errorCell = new TableCell
                                        {
                                            Text = error.SelectedCategoryName, // Customize how you want to display the error
                                            Height = 20
                                        };
                                        errorRow.Cells.Add(errorCell);

                                        List<string> errorTypes = new List<string>();
                                        foreach (var errorType in error.ErrorTypes)
                                        {
                                            errorTypes.Add(errorType.Name + "(" + @errorType.IsCriticalText + ")");
                                        }

                                        TableCell errorTypesCell = new TableCell
                                        {
                                            Text = string.Join(", ", errorTypes), // Customize how you want to display the error
                                            Height = 20
                                        };
                                        errorRow.Cells.Add(errorTypesCell);
                                        errorRow.Cells.Add(new TableCell() { Text = error.Comments, Height = 20 });

                                        errorsTable.Rows.Add(errorRow);


                                    }

                                    // Render the inner errors table to this cell
                                    using (StringWriter innerSw = new StringWriter())
                                    {
                                        using (HtmlTextWriter innerHtw = new HtmlTextWriter(innerSw))
                                        {
                                            errorsTable.RenderControl(innerHtw);
                                            cell.Text = innerSw.ToString(); // Add the rendered HTML of the errors table
                                        }
                                    }
                                }
                                else
                                {
                                    cell.Text = ""; // Add the rendered HTML of the errors table
                                }
                            }
                            else
                            {
                                // Default behavior for other properties
                                cell.Text = prop.Converter.ConvertToString(prop.GetValue(item));
                                cell.Height = 20;
                            }

                            row.Cells.Add(cell);
                        }
                        table.Rows.Add(row);
                    }

                    // Render the table into the HtmlTextWriter
                    table.RenderControl(htw);

                    // Output the rendered HTML table
                    output.Write(sw.ToString());
                }
            }
        }

        public ActionResult UploadOrders()
        {
            OrderUploadViewModel uploadViewModel = new OrderUploadViewModel();
            return View(uploadViewModel);
        }

        [HttpPost]
        public ActionResult UploadOrders(HttpPostedFileBase[] files)
        {
            OrderUploadViewModel uploadViewModel = new OrderUploadViewModel();
            if (this.Request.Files != null && this.Request.Files.Count > 0)
            {
                if (!string.IsNullOrEmpty(this.Request.Files[0].FileName))
                {
                    string mainPath = "";
                    bool anyErrors = false;

                    if (ConfigurationManager.AppSettings.Get("UPLOAD-FILEPATH") != null)
                    {
                        mainPath = ConfigurationManager.AppSettings.Get("UPLOAD-FILEPATH");
                    }

                    var uploads = this.Request.Files;

                    string newUploadGuid = Guid.NewGuid().ToString();
                    string orderUploadPath = "";

                    if (Directory.Exists(mainPath + @"\Data\NewUpload\"))
                    {
                        Directory.CreateDirectory(mainPath + @"\Data\NewUpload\");
                    }

                    if (!Directory.Exists(mainPath + @"\Data\NewUpload\" + newUploadGuid))
                    {
                        Directory.CreateDirectory(mainPath + @"\Data\NewUpload\" + newUploadGuid);
                    }

                    int fileInx = 0;
                    foreach (string requestFileName in this.Request.Files)
                    {
                        HttpPostedFileBase file = Request.Files[fileInx];

                        if (Path.GetExtension(file.FileName).ToUpper() == ".PDF")
                        {
                            file.SaveAs(mainPath + @"\Data\NewUpload\" + newUploadGuid + @"\" + file.FileName);
                        }

                        if (Path.GetExtension(file.FileName).ToUpper() == ".XLSX")
                        {
                            orderUploadPath = mainPath + @"\Data\NewUpload\" + newUploadGuid + Path.GetExtension(file.FileName);
                            file.SaveAs(orderUploadPath);
                        }

                        fileInx++;
                    }

                    var dataInExcel = readDataFromExcel(orderUploadPath, "[All Orders$]");


                    var allCrns = db.CRNs.Where(x => x.IsVisibleInMainApplication == true).ToList();

                    List<OrderUploadModel> uploadModelItems = new List<OrderUploadModel>();
                    List<Audit> titleOrders = new List<Audit>();
                    foreach (DataRow dataRow in dataInExcel.Rows)
                    {
                        Audit newTitleOrder = new Audit();
                        OrderUploadModel orderUploadModel = new OrderUploadModel();
                        newTitleOrder.StatusId = 1;
                        newTitleOrder.TaskId = 1;
                        newTitleOrder.UserCreated = 1;

                        var crnName = dataRow["OPERATION"].ToString();

                        crnName = crnName.ToUpper() == "FIDELITY TUSTIN RESALE" ? "Fidelity Tustin" : crnName;

                        var crn = allCrns.FirstOrDefault(x => x.CRNNAME.ToUpper() == crnName.ToUpper());

                        if (crn != null)
                        {
                            newTitleOrder.CrnId = crn.CRNID;
                            orderUploadModel.Customer = crnName;
                        }
                        else
                        {
                            anyErrors = true;
                            orderUploadModel.Message = orderUploadModel.Message + " - INVALID CRN - ";
                        }


                        newTitleOrder.OrderNo = dataRow["ORDER_NUMBER"].ToString();
                        orderUploadModel.OrderNumber = newTitleOrder.OrderNo;

                        var senderEmailAddress = dataRow["SENDEREMAILADDRESS"].ToString();

                        if (!string.IsNullOrEmpty(senderEmailAddress))
                        {
                            var senderId = db.AuditSenders.FirstOrDefault(x => x.EmailAddress.Equals(senderEmailAddress, StringComparison.OrdinalIgnoreCase));

                            if (senderId != null)
                            {
                                newTitleOrder.SenderId = senderId.Id;
                            }
                        }
                        else
                        {
                            anyErrors = true;
                            orderUploadModel.Message = orderUploadModel.Message + " - INVALID SENDER - ";
                        }

                        var productType = dataRow["PRODUCTTYPE"].ToString();

                        if (!string.IsNullOrEmpty(productType))
                        {
                            var requestType = db.AuditRequestTypes.FirstOrDefault(x => x.Name.Equals(productType, StringComparison.OrdinalIgnoreCase));

                            if (requestType != null)
                            {
                                newTitleOrder.RequestTypeId = requestType.Id;
                            }
                        }
                        else
                        {
                            anyErrors = true;
                            orderUploadModel.Message = orderUploadModel.Message + " - INVALID PRODUCT TYPE - ";
                        }

                        var clientInstructions = dataRow["CLIENTINSTRUCTIONS"].ToString();
                        if (!string.IsNullOrEmpty(clientInstructions))
                        {
                            newTitleOrder.ClientInstructions = clientInstructions;
                        }

                        var county = dataRow["COUNTY"].ToString();
                        if (!string.IsNullOrEmpty(county))
                        {
                            newTitleOrder.County = county;
                        }

                        string receivedDateTime = "";
                        if (dataInExcel.Columns.Contains("RECEIVEDDATETIME(MM-DD-YYYY)"))
                        {
                            receivedDateTime = dataRow["RECEIVEDDATETIME(MM-DD-YYYY)"].ToString();
                        }
                        else if (dataInExcel.Columns.Contains("DATE_TIME(MM-DD-YYYY)"))
                        {
                            receivedDateTime = dataRow["DATE_TIME(MM-DD-YYYY)"].ToString();
                        }
                        else if (dataInExcel.Columns.Contains("RECEIVEDDATETIME"))
                        {
                            receivedDateTime = dataRow["RECEIVEDDATETIME"].ToString();
                        }
                        else if (dataInExcel.Columns.Contains("DATE_TIME"))
                        {
                            receivedDateTime = dataRow["DATE_TIME"].ToString();
                        }

                        orderUploadModel.ReceivedDateTime = receivedDateTime;

                        if (!string.IsNullOrEmpty(receivedDateTime))
                        {
                            string dateToParseString = receivedDateTime.Replace(" PDT", "").Replace(" PST", "").Trim();
                            string[] dateFormats = {
                                "MM-dd-yyyy HH:mm:ss", "MM-dd-yyyy hh:mm:ss tt", "MM-dd-yyyy H:mm:ss", "MM-dd-yyyy h:mm:ss tt",
                                "MM-dd-yyyy HH:mm", "MM-dd-yyyy hh:mm tt", "MM-dd-yyyy H:mm", "MM-dd-yyyy h:mm tt", "MM-dd-yyyy",
                                "M-d-yyyy HH:mm:ss", "M-d-yyyy hh:mm:ss tt", "M-d-yyyy H:mm:ss", "M-d-yyyy h:mm:ss tt",
                                "M-d-yyyy HH:mm", "M-d-yyyy hh:mm tt", "M-d-yyyy H:mm", "M-d-yyyy h:mm tt", "M-d-yyyy",
                                "MM/dd/yyyy HH:mm:ss", "MM/dd/yyyy hh:mm:ss tt", "MM/dd/yyyy H:mm:ss", "MM/dd/yyyy h:mm:ss tt",
                                "MM/dd/yyyy HH:mm", "MM/dd/yyyy hh:mm tt", "MM/dd/yyyy H:mm", "MM/dd/yyyy h:mm tt", "MM/dd/yyyy",
                                "M/d/yyyy HH:mm:ss", "M/d/yyyy hh:mm:ss tt", "M/d/yyyy H:mm:ss", "M/d/yyyy h:mm:ss tt",
                                "M/d/yyyy HH:mm", "M/d/yyyy hh:mm tt", "M/d/yyyy H:mm", "M/d/yyyy h:mm tt", "M/d/yyyy"
                            };

                            DateTime pdtDate;
                            bool isParsed = DateTime.TryParseExact(dateToParseString, dateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out pdtDate);
                            if (!isParsed)
                            {
                                isParsed = DateTime.TryParse(dateToParseString, new CultureInfo("en-US"), DateTimeStyles.None, out pdtDate);
                            }

                            if (isParsed)
                            {
                                newTitleOrder.DateCreated = pdtDate;
                            }
                            else
                            {
                                anyErrors = true;
                                orderUploadModel.Message = orderUploadModel.Message + " - INVALID RECEIVED DATE TIME (Expected MM-DD-YYYY) - ";
                            }
                        }
                        else
                        {
                            newTitleOrder.DateCreated = DateTime.Now;
                        }

                        if (uploadModelItems.Any(x => x.OrderNumber.Equals(orderUploadModel.OrderNumber)))
                        {
                            orderUploadModel.Message = orderUploadModel.Message + " DUPLICATE ORDER";
                            anyErrors = true;
                        }

                        string isRush = dataRow["ISRUSH"].ToString();

                        if (!string.IsNullOrEmpty(isRush))
                        {
                            if (isRush == "YES" || isRush == "NO")
                            {
                                newTitleOrder.IsRushOrder = isRush == "YES";
                            }
                            else
                            {
                                orderUploadModel.Message = orderUploadModel.Message + " Wrong value in ISRUSH";
                                anyErrors = true;
                            }
                        }
                        else
                        {
                            orderUploadModel.Message = orderUploadModel.Message + " Wrong value in ISRUSH";
                            anyErrors = true;
                        }


                        uploadModelItems.Add(orderUploadModel);

                        titleOrders.Add(newTitleOrder);
                    }

                    if (!anyErrors)
                    {
                        uploadViewModel.AnyErrors = false;
                        Session.Add("NEWORDERTOSAVE", titleOrders);
                    }
                    else
                    {
                        uploadViewModel.AnyErrors = true;
                    }

                    uploadViewModel.Items = uploadModelItems;
                }
            }

            return View(uploadViewModel);
        }

        public ActionResult SaveUploadedOrders()
        {
            try
            {


                List<Audit> titleOrders = Session["NEWORDERTOSAVE"] as List<Audit>;

                if (titleOrders != null)
                {
                    var allCrns = db.CRNs.Where(x => x.IsVisibleInMainApplication == true).ToList();

                    foreach (Audit titleOrder in titleOrders)
                    {
                        var crnObject = allCrns.FirstOrDefault(x => x.CRNID == titleOrder.CrnId);


                        if (crnObject != null)
                        {
                            db.Audits.Add(titleOrder);
                        }
                        else
                        {
                            ViewBag.ValidationErrors = "NO CRN";
                        }
                    }


                    db.SaveChanges();

                    Session.Remove("NEWORDERTOSAVE");
                }
            }
            catch (DbEntityValidationException dbEx)
            {
                List<string> validationErrorList = new List<string>();
                foreach (var validationErrors in dbEx.EntityValidationErrors)
                {
                    foreach (var validationError in validationErrors.ValidationErrors)
                    {
                        validationErrorList.Add(string.Format("Property: {0} Error: {1}", validationError.PropertyName, validationError.ErrorMessage));
                    }
                }
                ViewBag.ValidationErrors = string.Join(",", validationErrorList);
            }

            return View();
        }

        public ActionResult DownloadSampleExcel()
        {
            // Path to the sample Excel file
            string filePath = Server.MapPath("~/SampleUpload.xlsx");

            // Set the content type and header for the file
            string contentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
            string fileName = Path.GetFileName(filePath);

            // Return the file as a file result
            return File(filePath, contentType, fileName);
        }

        public ActionResult MakeRush(int orderId)
        {
            Audit txOrder = db.Audits.Find(orderId);

            ViewBag.OrderNo = txOrder.OrderNo;

            return View();
        }

        public ActionResult MakeNormal(int orderId)
        {
            Audit txOrder = db.Audits.Find(orderId);

            txOrder.IsRushOrder = false;

            db.SaveChanges();

            return RedirectToAction("Details", new { id = txOrder.Id });
        }

        [HttpPost, ActionName("MakeRush")]
        [ValidateAntiForgeryToken]
        public ActionResult MakeRushConfirmed(int orderId, string comments)
        {
            USERINFO userInfo = (USERINFO)Session["UserInfo"];
            if (userInfo == null)
            {
                return RedirectToAction("Login", "Account");
            }

            Audit txOrder = db.Audits.Find(orderId);

            txOrder.IsRushOrder = true;
            txOrder.RushOrderComments = comments;

            db.SaveChanges();

            return RedirectToAction("Details", new { id = txOrder.Id });
        }

        private void sendMail(string mailTo, string from, string subject, string bodyContent, List<AuditDocument> AuditDocuments, string mailCC = null, bool isHtml = false)
        {
            var emailMessage = new MailMessage();

            emailMessage.From = new MailAddress(from);

            foreach (var emailAddressItem in mailTo.Split(';'))
            {
                emailMessage.To.Add(new MailAddress(emailAddressItem));
            }

            if (!string.IsNullOrEmpty(mailCC))
            {
                foreach (var emailAddressItem in mailCC.Split(';'))
                {
                    emailMessage.CC.Add(new MailAddress(emailAddressItem));
                }
            }

            var smtpServerConfig = ConfigurationManager.AppSettings.Get("SMTP-SERVERNAME");
            var smtpUserConfig = ConfigurationManager.AppSettings.Get("SMTP-USERNAME");
            var smtpPasswordConfig = ConfigurationManager.AppSettings.Get("SMTP-PASSWORD");

            string smtpServer = !string.IsNullOrEmpty(smtpServerConfig) ? smtpServerConfig : "smtp.fnfsocal.com";
            string smtpUser = !string.IsNullOrEmpty(smtpUserConfig) ? smtpUserConfig : "si@fnfsocal.com";
            string smtpPassword = !string.IsNullOrEmpty(smtpPasswordConfig) ? smtpPasswordConfig : "Title@123";

            var smtpEmailClient = new SmtpClient(smtpServer);
            smtpEmailClient.UseDefaultCredentials = true;
            smtpEmailClient.DeliveryMethod = SmtpDeliveryMethod.Network;
            smtpEmailClient.EnableSsl = false;
            smtpEmailClient.Credentials = new NetworkCredential(smtpUser, smtpPassword);

            emailMessage.Subject = subject;
            emailMessage.Body = bodyContent;
            emailMessage.IsBodyHtml = isHtml;

            if (AuditDocuments != null && AuditDocuments.Count > 0)
            {
                List<string> fileToDelete = new List<string>();
                var uploadFilePath = ConfigurationManager.AppSettings.Get("UPLOAD-FILEPATH");
                var attachmentTempFolder = uploadFilePath + "\\" + AuditDocuments[0].AuditId.ToString();
                if (!Directory.Exists(attachmentTempFolder))
                {
                    Directory.CreateDirectory(attachmentTempFolder);
                }

                foreach (AuditDocument AuditDoc in AuditDocuments)
                {
                    var newFileName = attachmentTempFolder + "\\" + AuditDoc.FileName;
                    fileToDelete.Add(newFileName);
                    System.IO.File.Copy(AuditDoc.DocumentPath, newFileName);
                    emailMessage.Attachments.Add(new Attachment(newFileName));
                }
            }

            try
            {
                smtpEmailClient.Send(emailMessage);
            }
            catch (Exception exe) { }
        }

        private DataTable readDataFromExcel(string filePath, string sheetName)
        {
            string connStr = String.Format(@"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={0};Extended Properties=""Excel 12.0 Xml;HDR=YES""", filePath);
            OleDbConnection oleDbConnection = new OleDbConnection(connStr);

            oleDbConnection.Open();

            string query = string.Format("SELECT * FROM {0}", sheetName);

            OleDbCommand command = new OleDbCommand(query, oleDbConnection);
            OleDbDataAdapter dataAdapter = new OleDbDataAdapter(command);

            DataTable dtTable = new DataTable();
            dataAdapter.Fill(dtTable);
            oleDbConnection.Close();

            return dtTable;
        }

        public ActionResult RushOrders()
        {
            List<RushOrderReportViewModel> viewModel = new List<RushOrderReportViewModel>();

            List<int> blockedAuditIds = new List<int>();
            try
            {
                blockedAuditIds = db.Database.SqlQuery<int>(
                    @"SELECT a.Id FROM Audits a
                      INNER JOIN TitleOrders t ON (t.Id = a.TitleOrderId OR (a.TitleOrderId IS NULL AND t.OrderNo = a.OrderNo))
                      WHERE a.StatusId NOT IN (4, 5)
                        AND ((a.TaskId = 4 AND t.StatusId != 6 AND (t.TaskId IN (1, 2, 7) OR (t.TaskId = 3 AND t.AuditEndTime IS NULL)))
                          OR (a.TaskId = 5 AND t.StatusId != 6 AND (t.TaskId IN (1, 2, 7, 3, 4) OR (t.TaskId = 5 AND t.ProofingEndTime IS NULL))))").ToList();
            }
            catch { }

            var rushAudits = db.Audits.Where(x => x.IsRushOrder == true && x.StatusId != 4 && x.StatusId != 5);
            if (blockedAuditIds.Count > 0)
            {
                rushAudits = rushAudits.Where(x => !blockedAuditIds.Contains(x.Id));
            }

            var groupByCrn = (from k in rushAudits
                              group k by k.CrnId into grp
                              select new { key = grp.Key, Count = grp.Count() }).ToList();

            foreach (var crn in db.CRNs.Where(x => x.IsVisibleInMainApplication == true))
            {
                var grpItem = groupByCrn.FirstOrDefault(x => x.key == crn.CRNID);
                RushOrderReportViewModel rushOrder = new RushOrderReportViewModel();
                rushOrder.CrnId = crn.CRNID;
                rushOrder.OfficeName = crn.CRNDISPLAYNAME;

                if (grpItem != null)
                {
                    rushOrder.Count = grpItem.Count;
                }
                else
                {
                    rushOrder.Count = 0;
                }
                if (rushOrder.Count > 0)
                {
                    viewModel.Add(rushOrder);
                }
            }

            return View(viewModel);
        }

        public ActionResult RushOrderDetails(int? crnId)
        {
            List<int> blockedAuditIds = new List<int>();
            try
            {
                blockedAuditIds = db.Database.SqlQuery<int>(
                    @"SELECT a.Id FROM Audits a
                      INNER JOIN TitleOrders t ON (t.Id = a.TitleOrderId OR (a.TitleOrderId IS NULL AND t.OrderNo = a.OrderNo))
                      WHERE a.StatusId NOT IN (4, 5)
                        AND ((a.TaskId = 4 AND t.StatusId != 6 AND (t.TaskId IN (1, 2, 7) OR (t.TaskId = 3 AND t.AuditEndTime IS NULL)))
                          OR (a.TaskId = 5 AND t.StatusId != 6 AND (t.TaskId IN (1, 2, 7, 3, 4) OR (t.TaskId = 5 AND t.ProofingEndTime IS NULL))))").ToList();
            }
            catch { }

            var titleOrders = db.Audits.Where(x => x.IsRushOrder == true && x.StatusId != 4 && x.StatusId != 5);
            if (blockedAuditIds.Count > 0)
            {
                titleOrders = titleOrders.Where(x => !blockedAuditIds.Contains(x.Id));
            }

            if (crnId.HasValue)
            {
                titleOrders = titleOrders.Where(x => x.CrnId == crnId.Value);
            }
            titleOrders = titleOrders.Include(x => x.CRN).Include(x => x.AuditRequestType).Include(x => x.AuditTask).Include(y => y.AuditHolds);
            var rushList = titleOrders.OrderBy(x => x.CRN.CRNNAME).ThenBy(x => x.DateCreated).ToList();
            PopulateAuditTitleOrderDetails(rushList);
            return View(rushList);
        }

        public ActionResult OrderAssignment(int? crnId, int? taskId, int? requestTypeId, bool? isRush, string groupName)
        {
            USERINFO userInfo = (USERINFO)Session["UserInfo"];
            if (userInfo == null)
            {
                return RedirectToAction("Login", "Account");
            }

            FilterService filterService = new FilterService(db, regionCode, userInfo.USERID);

            if (!crnId.HasValue && !taskId.HasValue && !requestTypeId.HasValue)
            {
                //Try loading it from filter if any.
                var uiFilter = filterService.GetFilter(AuditUiFilter);

                if (uiFilter != null)
                {
                    AuditUiFilter titleOrderFilter = JsonConvert.DeserializeObject<AuditUiFilter>(uiFilter.FilterJson);

                    if (titleOrderFilter != null)
                    {
                        crnId = titleOrderFilter.CrnId;
                        taskId = titleOrderFilter.TaskId;
                        requestTypeId = titleOrderFilter.RequestTypeId;
                    }
                }
            }
            else
            {
                AuditUiFilter titleOrderFilterToSave = new AuditUiFilter() { CrnId = crnId, TaskId = taskId, RequestTypeId = requestTypeId };
                filterService.SaveFilter(AuditUiFilter, JsonConvert.SerializeObject(titleOrderFilterToSave));
            }

            var titleOrders = (from k in db.Audits.Include(t => t.AuditStatus)
                .Include(t => t.AuditTask)
                .Include(t => t.AuditRequestType)

                               where k.StatusId != 3 && k.StatusId != 4 && k.StatusId != 5 && !k.AuditTimeEntries.Any(x => x.IsInprogress)
                               select k).AsQueryable();



            if (!taskId.HasValue)
            {
                titleOrders = titleOrders.Where(x => x.TaskId == 1);
            }
            else
            {
                titleOrders = titleOrders.Where(x => x.TaskId == taskId.Value);
            }

            if (taskId.HasValue && taskId.Value == 4)
            {
                try
                {
                    var blockedAuditIds = db.Database.SqlQuery<int>(
                        @"SELECT a.Id FROM Audits a
                          INNER JOIN TitleOrders t ON (t.Id = a.TitleOrderId OR (a.TitleOrderId IS NULL AND t.OrderNo = a.OrderNo))
                          WHERE a.TaskId = 4 
                            AND t.StatusId != 6
                            AND (t.TaskId IN (1, 2, 7) OR (t.TaskId = 3 AND t.AuditEndTime IS NULL))").ToList();

                    if (blockedAuditIds.Count > 0)
                    {
                        titleOrders = titleOrders.Where(x => !blockedAuditIds.Contains(x.Id));
                    }
                }
                catch { }
            }
            else if (taskId.HasValue && taskId.Value == 5)
            {
                try
                {
                    var blockedAuditIds = db.Database.SqlQuery<int>(
                        @"SELECT a.Id FROM Audits a
                          INNER JOIN TitleOrders t ON (t.Id = a.TitleOrderId OR (a.TitleOrderId IS NULL AND t.OrderNo = a.OrderNo))
                          WHERE a.TaskId = 5 
                            AND t.StatusId != 6
                            AND (t.TaskId IN (1, 2, 7, 3, 4) OR (t.TaskId = 5 AND t.ProofingEndTime IS NULL))").ToList();

                    if (blockedAuditIds.Count > 0)
                    {
                        titleOrders = titleOrders.Where(x => !blockedAuditIds.Contains(x.Id));
                    }
                }
                catch { }
            }

            if (requestTypeId.HasValue)
            {
                titleOrders = titleOrders.Where(x => x.RequestTypeId == requestTypeId.Value);
            }

            List<int> allowedCrnIdsForThisUser = db.CRNs.Where(x => x.IsVisibleInMainApplication == true).Select(x => x.CRNID).ToList();
            if (!string.IsNullOrEmpty(groupName))
            {
                allowedCrnIdsForThisUser = (from crn in db.CRNs
                                            where crn.GroupName == groupName
                                            select crn.CRNID).ToList();
            }


            if (crnId.HasValue)
            {
                titleOrders = titleOrders.Where(x => x.CrnId == crnId.Value);
            }
            else
            {
                titleOrders = titleOrders.Where(x => allowedCrnIdsForThisUser.Contains(x.CrnId));
            }

            if (isRush.HasValue)
            {
                titleOrders = titleOrders.Where(x => x.IsRushOrder == isRush.Value);
            }

            AuditTimeEntry timeEntry = db.AuditTimeEntries.FirstOrDefault(x => x.IsInprogress && x.UserId == userInfo.USERID);

            if (timeEntry != null)
            {
                ViewBag.InprogressAuditId = timeEntry.AuditId;
            }

            List<int> allowedTaskIts = db.AuditTasks.OrderBy(x => x.SortOrder).Select(x => x.Id).ToList();

            List<Rush> rushes = new List<Rush>();
            rushes.Add(new Rush(false, "No"));
            rushes.Add(new Rush(true, "Yes"));

            ViewBag.TaskId = new SelectList(db.AuditTasks.Where(x => allowedTaskIts.Contains(x.Id)).OrderBy(x => x.SortOrder), "Id", "Name", taskId ?? 1);
            var orderAssignmentReqTypes = db.AuditRequestTypes.ToList()
                .Select(x => new { Id = x.Id, Name = (x.Name == "Other" || x.Name == "Others") ? "JLP" : x.Name })
                .ToList();
            ViewBag.RequestTypeId = new SelectList(orderAssignmentReqTypes, "Id", "Name", requestTypeId ?? 0);
            ViewBag.CrnId = new SelectList(db.CRNs.Where(x => x.IsVisibleInMainApplication == true), "CRNID", "CRNDISPLAYNAME", crnId ?? 0);
            ViewBag.IsRush = new SelectList(rushes, "Key", "Value", requestTypeId);
            ViewBag.UserInfos = new SelectList(db.USERINFOes.OrderBy(x => x.USERNAME).ToList(), "USERID", "USERNAME");
            var offices = db.CRNs.Where(x => x.IsVisibleInMainApplication == true).ToList();
            ViewBag.Crns = offices.Select(x => new { x.CRNID, x.CRNNAME, x.GroupName }).ToList();
            ViewBag.OfficeGroups = db.CRNs.Where(x => x.IsVisibleInMainApplication == true).Select(x => x.GroupName).Distinct().ToList();
            ViewBag.GroupName = groupName;

            var items = titleOrders.ToList();

            foreach (var item in items.Where(x => x.UserAssigned.HasValue))
            {
                var userInfoObj = db.USERINFOes.FirstOrDefault(x => x.USERID == item.UserAssigned.Value);

                if (userInfoObj != null)
                {
                    item.UserAssignedName = userInfoObj.USERNAME;
                }
            }

            PopulateAuditTitleOrderDetails(items);
            items = items
                .OrderByDescending(x => x.IsRushOrder)
                .ThenBy(x => x.DateCreated)
                .ToList();

            return View(items);
        }

        [HttpPost]
        public int AssignUserToOrder(int? userId, List<int> titleOrderIds)
        {
            titleOrderIds.ForEach(orderId =>
            {
                Audit titleOrder = db.Audits.FirstOrDefault(x => x.Id == orderId);
                titleOrder.UserAssigned = userId;
            });

            return db.SaveChanges();
        }


        private List<AuditError> GetErrors(int AuditId)
        {
            List<AuditError> AuditErrors = new List<AuditError>();
            var tasks = db.AuditTasks.OrderBy(x => x.SortOrder).ToDictionary(x => x.Id, y => y.Name);
            var errorCategories = db.AuditErrorCategories.ToDictionary(x => x.Id, y => y.Name);
            var errorTypes = db.AuditErrorTypes.Select(x => new { x.Id, Name = x.Name, x.IsCritical }).ToList();

            var listOfErrors = db.AuditErrorJsons.Where(x => x.AuditId == AuditId);

            foreach (var AuditError in listOfErrors)
            {
                var errorDeObject = JsonConvert.DeserializeObject<List<AuditError>>(AuditError.OrderErrorJson);

                if (errorDeObject != null)
                {
                    foreach (var item in errorDeObject)
                    {
                        item.TaskId = AuditError.TaskId;
                        item.TaskName = tasks.ContainsKey(AuditError.TaskId) ? tasks[AuditError.TaskId] : "";
                        item.SelectedCategoryName = errorCategories.ContainsKey(item.SelectedCategory) ? errorCategories[item.SelectedCategory] : "";
                        item.ErrorTypes = new List<AuditErrorTypeLite>();
                        if (item.SelectedType != null)
                        {
                            foreach (var selectedType in item.SelectedType)
                            {
                                var errorTypeItem = errorTypes.FirstOrDefault(x => x.Id == selectedType);

                                if (errorTypeItem != null)
                                {
                                    item.ErrorTypes.Add(new AuditErrorTypeLite() { Id = selectedType, Name = errorTypeItem.Name, IsCriticalText = errorTypeItem.IsCritical ? "C" : "NC" });
                                }
                            }
                        }
                    }

                    AuditErrors.AddRange(errorDeObject);
                }
            }

            return AuditErrors;
        }

        private void sendErrorEmail(int AuditId, int taskId, string orderErrorJson, int timeEntryId)
        {
            var audit = db.Audits.Include(x => x.CRN).FirstOrDefault(x => x.Id == AuditId);
            if (audit == null) return;

            var tasks = db.AuditTasks.OrderBy(x => x.SortOrder).ToDictionary(x => x.Id, y => y.Name);
            var errorCategories = db.AuditErrorCategories.ToDictionary(x => x.Id, y => y.Name);
            var errorTypes = db.AuditErrorTypes.Select(x => new { x.Id, Name = x.Name, x.IsCritical }).ToList();

            var errorDeObject = JsonConvert.DeserializeObject<List<AuditError>>(orderErrorJson);
            if (errorDeObject == null || errorDeObject.Count == 0) return;

            foreach (var item in errorDeObject)
            {
                if (tasks.ContainsKey(taskId)) item.TaskName = tasks[taskId];
                if (errorCategories.ContainsKey(item.SelectedCategory)) item.SelectedCategoryName = errorCategories[item.SelectedCategory];

                item.ErrorTypes = new List<AuditErrorTypeLite>();
                if (item.SelectedType != null)
                {
                    foreach (var selectedType in item.SelectedType)
                    {
                        var errorTypeItem = errorTypes.FirstOrDefault(x => x.Id == selectedType);
                        if (errorTypeItem != null)
                        {
                            item.ErrorTypes.Add(new AuditErrorTypeLite() { Id = selectedType, Name = errorTypeItem.Name, IsCriticalText = errorTypeItem.IsCritical ? "C" : "NC" });
                        }
                    }
                }
            }

            int? titleOrderId = audit.TitleOrderId;
            if (!titleOrderId.HasValue && !string.IsNullOrEmpty(audit.OrderNo))
            {
                titleOrderId = db.Database.SqlQuery<int?>("SELECT TOP 1 Id FROM TitleOrders WHERE OrderNo = @p0", audit.OrderNo.Trim()).FirstOrDefault();

                if (!titleOrderId.HasValue)
                {
                    var cleanOrderNo = audit.OrderNo.Trim();
                    try
                    {
                        titleOrderId = db.Database.SqlQuery<int?>(
                            "SELECT TOP 1 Id FROM TitleOrders WHERE @p0 LIKE '%' + OrderNo + '%' OR OrderNo LIKE '%' + @p0 + '%'", cleanOrderNo).FirstOrDefault();
                    }
                    catch { }
                }
            }

            var titleTaskEmployees = GetTaskEmployeesFromTitleOrder(titleOrderId);
            var recipientEmails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Add email of employee who did the error
            foreach (var err in errorDeObject)
            {
                if (!string.IsNullOrWhiteSpace(err.ErrorDoneByEmail) && IsValidEmail(err.ErrorDoneByEmail))
                {
                    recipientEmails.Add(err.ErrorDoneByEmail.Trim());
                }
                else if (err.ErrorDoneById.HasValue)
                {
                    var user = db.USERINFOes.FirstOrDefault(u => u.USERID == err.ErrorDoneById.Value);
                    if (user != null && !string.IsNullOrWhiteSpace(user.EMAIL) && IsValidEmail(user.EMAIL))
                    {
                        recipientEmails.Add(user.EMAIL.Trim());
                    }
                }
                else
                {
                    TaskEmployeeDto matchedTaskEmp = null;
                    bool resolvedFromCategory = !string.IsNullOrWhiteSpace(err.SelectedCategoryName)
                        && titleTaskEmployees.TryGetValue(err.SelectedCategoryName.Trim(), out matchedTaskEmp)
                        && matchedTaskEmp != null
                        && IsValidEmail(matchedTaskEmp.Email);

                    if (resolvedFromCategory)
                    {
                        recipientEmails.Add(matchedTaskEmp.Email.Trim());
                    }
                    else if (!string.IsNullOrWhiteSpace(err.ErrorDoneBy))
                    {
                        string lookupName = err.ErrorDoneBy.Trim();
                        var user = db.USERINFOes.FirstOrDefault(u => u.USERNAME == lookupName || u.FULLNAME == lookupName);
                        if (user != null && !string.IsNullOrWhiteSpace(user.EMAIL) && IsValidEmail(user.EMAIL))
                        {
                            recipientEmails.Add(user.EMAIL.Trim());
                        }
                    }
                }
            }

            // Also add all employee(s) involved in the order from TitleOrders
            foreach (var emp in titleTaskEmployees.Values)
            {
                if (!string.IsNullOrWhiteSpace(emp.Email))
                {
                    recipientEmails.Add(emp.Email.Trim());
                }
            }

            // Determine FLM based on office-wise segregation
            string flmEmails = GetFlmEmailForOrder(audit, titleTaskEmployees.Values);
            foreach (var flm in flmEmails.Split(';', ','))
            {
                if (!string.IsNullOrWhiteSpace(flm) && IsValidEmail(flm))
                {
                    recipientEmails.Add(flm.Trim());
                }
            }

            if (recipientEmails.Count == 0)
            {
                string defaultEmail = !string.IsNullOrEmpty(ConfigurationManager.AppSettings.Get("ERROREMAIL-TO")) ? ConfigurationManager.AppSettings.Get("ERROREMAIL-TO") : "ffaudit@firstfocusbpo.com";
                recipientEmails.Add(defaultEmail);
            }

            string holdEmailFrom = !string.IsNullOrEmpty(ConfigurationManager.AppSettings.Get("ERROREMAIL-FROM")) ? ConfigurationManager.AppSettings.Get("ERROREMAIL-FROM") : "notifications@ftbpo.com";

            string emailContent = GenerateErrorReportHtml(errorDeObject);
            string taskName = tasks.ContainsKey(taskId) ? tasks[taskId] : "";
            string officeName = audit.CRN != null ? audit.CRN.CRNNAME : "";
            string subject = string.Format("FNT Audit - Errors in - Order No: {0}, Office: {1}, Task: {2}", audit.OrderNo, officeName, taskName);

            string mailTo = string.Join(";", recipientEmails);
            sendMail(mailTo, holdEmailFrom, subject, emailContent, null, true);
        }

        private static bool IsValidEmail(string email)
        {
            if (string.IsNullOrWhiteSpace(email)) return false;
            email = email.Trim();
            try
            {
                var addr = new System.Net.Mail.MailAddress(email);
                return addr.Address == email && email.Contains("@") && email.Contains(".");
            }
            catch
            {
                return false;
            }
        }

        private string GetFlmEmailForOrder(Audit audit, IEnumerable<TaskEmployeeDto> involvedEmployees)
        {
            var flmEmails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            string octFlm = ConfigurationManager.AppSettings.Get("FLM-EMAIL-OCT") ?? "octflm@firstfocusbpo.com";
            string mtcFlm = ConfigurationManager.AppSettings.Get("FLM-EMAIL-MTC") ?? "mtcflm@firstfocusbpo.com";
            string cwltFlm = ConfigurationManager.AppSettings.Get("FLM-EMAIL-CWLT") ?? ConfigurationManager.AppSettings.Get("FLM-EMAIL-COMMONWEALTH") ?? "cwltflm@firstfocusbpo.com";
            string lawyersFlm = ConfigurationManager.AppSettings.Get("FLM-EMAIL-LAWYERS") ?? ConfigurationManager.AppSettings.Get("FLM-EMAIL-LTIC") ?? "lawyersflm@firstfocusbpo.com";
            string ticorFlm = ConfigurationManager.AppSettings.Get("FLM-EMAIL-TICOR") ?? "ticorflm@firstfocusbpo.com";
            string fnfFlm = ConfigurationManager.AppSettings.Get("FLM-EMAIL-FNF") ?? ConfigurationManager.AppSettings.Get("FLM-EMAIL-DEFAULT") ?? "ffaudit@firstfocusbpo.com";
            string hospetFlm = ConfigurationManager.AppSettings.Get("FLM-EMAIL-HOSPET") ?? "hospetflm@firstfocusbpo.com";
            string defaultFlm = ConfigurationManager.AppSettings.Get("FLM-EMAIL-DEFAULT") ?? "ffaudit@firstfocusbpo.com";
            string managersEmail = ConfigurationManager.AppSettings.Get("ERROREMAIL-TO") ?? "managers@firstfocusbpo.com";

            string groupName = audit.CRN != null ? (audit.CRN.GroupName ?? "") : "";
            string crnName = audit.CRN != null ? (audit.CRN.CRNNAME ?? "") : "";

            // Check office-specific email configured on CRN master
            if (audit.CRN != null && !string.IsNullOrWhiteSpace(audit.CRN.ErrorEmailTo))
            {
                foreach (var em in audit.CRN.ErrorEmailTo.Split(';', ','))
                {
                    if (IsValidEmail(em)) flmEmails.Add(em.Trim());
                }
            }

            // 1. Orange Coast Title
            if (groupName.IndexOf("ORANGE COAST", StringComparison.OrdinalIgnoreCase) >= 0 ||
                crnName.IndexOf("ORANGE COAST", StringComparison.OrdinalIgnoreCase) >= 0 ||
                groupName.IndexOf("OCT", StringComparison.OrdinalIgnoreCase) >= 0 ||
                crnName.IndexOf("OCT", StringComparison.OrdinalIgnoreCase) >= 0 ||
                audit.CrnId == 37)
            {
                flmEmails.Add(octFlm);
            }
            // 2. Monarch Title Company
            else if (groupName.IndexOf("MONARCH", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     crnName.IndexOf("MONARCH", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     groupName.IndexOf("MTC", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     crnName.IndexOf("MTC", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     audit.CrnId == 38)
            {
                flmEmails.Add(mtcFlm);
            }
            // 3. Commonwealth
            else if (groupName.IndexOf("COMMONWEALTH", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     crnName.IndexOf("COMMONWEALTH", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     groupName.IndexOf("CWLT", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     crnName.IndexOf("CWLT", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                flmEmails.Add(cwltFlm);
            }
            // 4. Lawyers Title Company
            else if (groupName.IndexOf("LAWYERS", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     crnName.IndexOf("LAWYERS", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     groupName.IndexOf("LTIC", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     crnName.IndexOf("LTIC", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                flmEmails.Add(lawyersFlm);
            }
            // 5. Ticor Title
            else if (groupName.IndexOf("TICOR", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     crnName.IndexOf("TICOR", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                flmEmails.Add(ticorFlm);
            }
            // 6. FNF Office / Default
            else
            {
                flmEmails.Add(fnfFlm);
            }

            // Always add default audit team and managers for guaranteed delivery
            flmEmails.Add(defaultFlm);
            if (!string.IsNullOrWhiteSpace(managersEmail))
            {
                foreach (var m in managersEmail.Split(';', ','))
                {
                    if (IsValidEmail(m)) flmEmails.Add(m.Trim());
                }
            }

            if (involvedEmployees != null && involvedEmployees.Any(e => string.Equals(e.Location, "HOSPET", StringComparison.OrdinalIgnoreCase)))
            {
                flmEmails.Add(hospetFlm);
            }

            return string.Join(";", flmEmails);
        }

        public Dictionary<string, TaskEmployeeDto> GetTaskEmployeesFromTitleOrder(int? titleOrderId)
        {
            var result = new Dictionary<string, TaskEmployeeDto>(StringComparer.OrdinalIgnoreCase);

            if (!titleOrderId.HasValue) return result;

            var data = db.Database.SqlQuery<TitleOrderRawDto>(@"
                SELECT TOP 1
                    t.SearchingDoneBy, t.SearchingDoneByUserId, ISNULL(NULLIF(uSearch.FULLNAME, ''), t.SearchingDoneBy) AS SearchingFullName, uSearch.EMAIL AS SearchingEmail, uSearch.LOCATION AS SearchingLocation,
                    t.ExaminingDoneBy, t.ExaminingDoneByUserId, ISNULL(NULLIF(uExam.FULLNAME, ''), t.ExaminingDoneBy) AS ExaminingFullName, uExam.EMAIL AS ExaminingEmail, uExam.LOCATION AS ExaminingLocation,
                    t.StarterCodeDoneBy, t.StarterCodeDoneByUserId, ISNULL(NULLIF(uStart.FULLNAME, ''), t.StarterCodeDoneBy) AS StarterCodeFullName, uStart.EMAIL AS StarterCodeEmail, uStart.LOCATION AS StarterCodeLocation,
                    COALESCE(NULLIF(t.AuditDoneBy, ''), uAudit.USERNAME, uAuditByName.USERNAME) AS AuditDoneBy,
                    COALESCE(t.AuditDoneByUserId, uAudit.USERID, uAuditByName.USERID) AS AuditDoneByUserId,
                    COALESCE(NULLIF(uAudit.FULLNAME, ''), NULLIF(uAuditByName.FULLNAME, ''), NULLIF(t.AuditDoneBy, ''), uAudit.USERNAME, uAuditByName.USERNAME) AS AuditFullName,
                    COALESCE(NULLIF(uAudit.EMAIL, ''), uAuditByName.EMAIL) AS AuditEmail,
                    COALESCE(NULLIF(uAudit.LOCATION, ''), uAuditByName.LOCATION) AS AuditLocation,
                    t.TypingDoneBy, t.TypingDoneByUserId, ISNULL(NULLIF(uType.FULLNAME, ''), t.TypingDoneBy) AS TypingFullName, uType.EMAIL AS TypingEmail, uType.LOCATION AS TypingLocation,
                    t.ProofingDoneBy, t.ProofingDoneByUserId, ISNULL(NULLIF(uProof.FULLNAME, ''), t.ProofingDoneBy) AS ProofingFullName, uProof.EMAIL AS ProofingEmail, uProof.LOCATION AS ProofingLocation,
                    t.QCDoneBy, t.QCDoneByUserId, ISNULL(NULLIF(uQC.FULLNAME, ''), t.QCDoneBy) AS QCFullName, uQC.EMAIL AS QCEmail, uQC.LOCATION AS QCLocation
                FROM TitleOrders t
                LEFT JOIN USERINFO uSearch ON t.SearchingDoneByUserId = uSearch.USERID
                LEFT JOIN USERINFO uExam ON t.ExaminingDoneByUserId = uExam.USERID
                LEFT JOIN USERINFO uStart ON t.StarterCodeDoneByUserId = uStart.USERID
                OUTER APPLY (
                    SELECT TOP 1 te.UserId
                    FROM TitleOrderTimeEntries te
                    WHERE te.TitleOrderId = t.Id AND te.TitleOrderTaskId = 3 AND te.EndTime IS NOT NULL
                    ORDER BY te.EndTime DESC
                ) teAudit
                LEFT JOIN USERINFO uAudit ON uAudit.USERID = COALESCE(t.AuditDoneByUserId, teAudit.UserId)
                OUTER APPLY (
                    SELECT TOP 1 ua.USERID, ua.USERNAME, ua.FULLNAME, ua.EMAIL, ua.LOCATION
                    FROM USERINFO ua
                    WHERE t.AuditDoneBy IS NOT NULL AND (ua.USERNAME = t.AuditDoneBy OR ua.FULLNAME = t.AuditDoneBy)
                ) uAuditByName
                LEFT JOIN USERINFO uType ON t.TypingDoneByUserId = uType.USERID
                LEFT JOIN USERINFO uProof ON t.ProofingDoneByUserId = uProof.USERID
                LEFT JOIN USERINFO uQC ON t.QCDoneByUserId = uQC.USERID
                WHERE t.Id = @p0
            ", titleOrderId.Value).FirstOrDefault();

            if (data != null)
            {
                var examiner = new TaskEmployeeDto
                {
                    Name = !string.IsNullOrWhiteSpace(data.ExaminingFullName) ? data.ExaminingFullName : data.ExaminingDoneBy,
                    UserId = data.ExaminingDoneByUserId,
                    Email = data.ExaminingEmail,
                    Location = data.ExaminingLocation
                };
                result["Examiner"] = examiner;
                result["Examining"] = examiner;

                var proofer = new TaskEmployeeDto
                {
                    Name = !string.IsNullOrWhiteSpace(data.ProofingFullName) ? data.ProofingFullName : data.ProofingDoneBy,
                    UserId = data.ProofingDoneByUserId,
                    Email = data.ProofingEmail,
                    Location = data.ProofingLocation
                };
                result["Proofer"] = proofer;
                result["Proofing"] = proofer;

                var typer = new TaskEmployeeDto
                {
                    Name = !string.IsNullOrWhiteSpace(data.TypingFullName) ? data.TypingFullName : data.TypingDoneBy,
                    UserId = data.TypingDoneByUserId,
                    Email = data.TypingEmail,
                    Location = data.TypingLocation
                };
                result["Typer"] = typer;
                result["Typing"] = typer;

                var searcher = new TaskEmployeeDto
                {
                    Name = !string.IsNullOrWhiteSpace(data.SearchingFullName) ? data.SearchingFullName : data.SearchingDoneBy,
                    UserId = data.SearchingDoneByUserId,
                    Email = data.SearchingEmail,
                    Location = data.SearchingLocation
                };
                result["Searcher"] = searcher;
                result["Searching"] = searcher;

                var starter = new TaskEmployeeDto
                {
                    Name = !string.IsNullOrWhiteSpace(data.StarterCodeFullName) ? data.StarterCodeFullName : data.StarterCodeDoneBy,
                    UserId = data.StarterCodeDoneByUserId,
                    Email = data.StarterCodeEmail,
                    Location = data.StarterCodeLocation
                };
                result["Starter Code"] = starter;

                var auditor = new TaskEmployeeDto
                {
                    Name = !string.IsNullOrWhiteSpace(data.AuditFullName) ? data.AuditFullName : data.AuditDoneBy,
                    UserId = data.AuditDoneByUserId,
                    Email = data.AuditEmail,
                    Location = data.AuditLocation
                };
                result["Audit"] = auditor;
                result["Auditor"] = auditor;
                result["Prelims Audit"] = auditor;

                var qc = new TaskEmployeeDto
                {
                    Name = !string.IsNullOrWhiteSpace(data.QCFullName) ? data.QCFullName : data.QCDoneBy,
                    UserId = data.QCDoneByUserId,
                    Email = data.QCEmail,
                    Location = data.QCLocation
                };
                result["QC"] = qc;
            }

            return result;
        }

        [HttpGet]
        public JsonResult GetTaskEmployeesByTitleOrderId(int? titleOrderId, int? auditId)
        {
            if (!titleOrderId.HasValue && auditId.HasValue)
            {
                var audit = db.Audits.Find(auditId.Value);
                if (audit != null)
                {
                    titleOrderId = audit.TitleOrderId;
                    if (!titleOrderId.HasValue && !string.IsNullOrEmpty(audit.OrderNo))
                    {
                        titleOrderId = db.Database.SqlQuery<int?>("SELECT TOP 1 Id FROM TitleOrders WHERE OrderNo = @p0", audit.OrderNo).FirstOrDefault();
                    }
                }
            }

            var employees = GetTaskEmployeesFromTitleOrder(titleOrderId);
            return Json(new { success = true, taskEmployees = employees }, JsonRequestBehavior.AllowGet);
        }

        public string GenerateErrorReportHtml(List<AuditError> AuditErrors)
        {
            var sb = new StringBuilder();

            sb.AppendLine("<h4>FNT Audit Error Report</h4>");

            // Group by TaskName
            var groupedErrors = AuditErrors
                .GroupBy(e => e.TaskName)
                .Select(group => new
                {
                    TaskName = group.Key,
                    Errors = group.ToList()
                })
                .ToList();

            sb.AppendLine("<table border='1' cellpadding='5' cellspacing='0' style='border-collapse: collapse; width: 100%; font-family: Arial, sans-serif; font-size: 13px;'>");
            sb.AppendLine("<thead>");
            sb.AppendLine("<tr style='background-color: #f2f2f2; font-weight: bold;'>");
            sb.AppendLine("<th style='padding: 8px;'>Task Name</th>");
            sb.AppendLine("<th style='padding: 8px;'>Error Category</th>");
            sb.AppendLine("<th style='padding: 8px;'>Error Types</th>");
            sb.AppendLine("<th style='padding: 8px;'>Error Done By</th>");
            sb.AppendLine("<th style='padding: 8px;'>Comments</th>");
            sb.AppendLine("</tr>");
            sb.AppendLine("</thead>");
            sb.AppendLine("<tbody>");

            foreach (var group in groupedErrors)
            {
                sb.AppendLine($"<tr><td colspan='5' style='background-color: #f9f9f9; font-weight: bold; padding: 8px;'>{group.TaskName}</td></tr>");

                foreach (var error in group.Errors)
                {
                    sb.AppendLine("<tr>");
                    sb.AppendLine("<td></td>");
                    sb.AppendLine($"<td style='padding: 8px;'>{error.SelectedCategoryName}</td>");

                    sb.AppendLine("<td style='padding: 8px;'>");
                    if (error.ErrorTypes != null)
                    {
                        foreach (var errorType in error.ErrorTypes)
                        {
                            sb.AppendLine($"{errorType.Name} ({errorType.IsCriticalText})<br />");
                        }
                    }
                    sb.AppendLine("</td>");

                    sb.AppendLine($"<td style='padding: 8px;'>{error.ErrorDoneBy}</td>");
                    sb.AppendLine($"<td style='padding: 8px;'>{error.Comments}</td>");
                    sb.AppendLine("</tr>");
                }
            }

            sb.AppendLine("</tbody>");
            sb.AppendLine("</table>");

            return sb.ToString();
        }

        private void sendMail(string mailTo, string from, string subject, string bodyContent, string mailCC = null, bool isHtml = false)
        {
            try
            {
                var emailMessage = new MailMessage();

                if (string.IsNullOrWhiteSpace(from) || !IsValidEmail(from))
                {
                    from = ConfigurationManager.AppSettings.Get("ERROREMAIL-FROM") ?? "notifications@firstfocusbpo.com";
                }
                emailMessage.From = new MailAddress(from.Trim());

                int validToCount = 0;
                foreach (var emailAddressItem in (mailTo ?? "").Split(';', ','))
                {
                    var trimmed = emailAddressItem.Trim();
                    if (IsValidEmail(trimmed))
                    {
                        emailMessage.To.Add(new MailAddress(trimmed));
                        validToCount++;
                    }
                }

                if (validToCount == 0)
                {
                    string defaultTo = ConfigurationManager.AppSettings.Get("ERROREMAIL-TO") ?? "ffaudit@firstfocusbpo.com";
                    emailMessage.To.Add(new MailAddress(defaultTo.Trim()));
                }

                if (!string.IsNullOrEmpty(mailCC))
                {
                    foreach (var emailAddressItem in mailCC.Split(';', ','))
                    {
                        var trimmed = emailAddressItem.Trim();
                        if (IsValidEmail(trimmed))
                        {
                            emailMessage.CC.Add(new MailAddress(trimmed));
                        }
                    }
                }

                var smtpServerConfig = ConfigurationManager.AppSettings.Get("SMTP-SERVERNAME");
                var smtpUserConfig = ConfigurationManager.AppSettings.Get("SMTP-USERNAME");
                var smtpPasswordConfig = ConfigurationManager.AppSettings.Get("SMTP-PASSWORD");

                string smtpServer = !string.IsNullOrEmpty(smtpServerConfig) ? smtpServerConfig : "smtp-mail.outlook.com";
                string smtpUser = !string.IsNullOrEmpty(smtpUserConfig) ? smtpUserConfig : "notifications@firstfocusbpo.com";
                string smtpPassword = !string.IsNullOrEmpty(smtpPasswordConfig) ? smtpPasswordConfig : "Title@#1234";

                var smtpEmailClient = new SmtpClient(smtpServer);
                smtpEmailClient.Port = 587;
                smtpEmailClient.DeliveryMethod = SmtpDeliveryMethod.Network;
                smtpEmailClient.EnableSsl = true;
                smtpEmailClient.UseDefaultCredentials = false;
                smtpEmailClient.Credentials = new NetworkCredential(smtpUser, smtpPassword);

                emailMessage.Subject = subject;
                emailMessage.Body = bodyContent;
                emailMessage.IsBodyHtml = isHtml;

                System.Net.ServicePointManager.SecurityProtocol = System.Net.SecurityProtocolType.Tls12;
                smtpEmailClient.Send(emailMessage);
            }
            catch (Exception exe)
            {
                System.Diagnostics.Trace.TraceError("sendMail error: " + exe.ToString());
            }
        }

        public JsonResult GetErrorCategories()
        {
            JsonResult jsonResult = new JsonResult() { JsonRequestBehavior = JsonRequestBehavior.AllowGet };

            jsonResult.Data = db.AuditErrorCategories.Select(x => new { x.Id, x.Name }).ToList();

            return jsonResult;
        }

        public JsonResult GetErrorTypes(int categoryId, int? auditId = null)
        {
            var types = db.AuditErrorTypes
                            .Where(t => t.AuditErrorCategoryId == categoryId)
                            .Select(t => new { t.Id, t.Name, t.IsCritical })
                            .ToList();

            var category = db.AuditErrorCategories.Find(categoryId);
            string catName = category != null ? category.Name : "";

            int? titleOrderId = null;
            if (auditId.HasValue)
            {
                var audit = db.Audits.Find(auditId.Value);
                if (audit != null)
                {
                    titleOrderId = audit.TitleOrderId;
                    if (!titleOrderId.HasValue && !string.IsNullOrEmpty(audit.OrderNo))
                    {
                        titleOrderId = db.Database.SqlQuery<int?>("SELECT TOP 1 Id FROM TitleOrders WHERE OrderNo = @p0", audit.OrderNo).FirstOrDefault();
                    }
                }
            }

            var employees = GetTaskEmployeesFromTitleOrder(titleOrderId);
            TaskEmployeeDto matchedEmployee = null;
            if (!string.IsNullOrEmpty(catName))
            {
                if (employees.ContainsKey(catName))
                {
                    matchedEmployee = employees[catName];
                }
                else
                {
                    foreach (var kvp in employees)
                    {
                        if (kvp.Key.IndexOf(catName, StringComparison.OrdinalIgnoreCase) >= 0 || catName.IndexOf(kvp.Key, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            matchedEmployee = kvp.Value;
                            break;
                        }
                    }
                }
            }

            return Json(new
            {
                errorTypes = types,
                errorDoneBy = matchedEmployee != null ? matchedEmployee.Name : "",
                errorDoneById = matchedEmployee != null ? matchedEmployee.UserId : null,
                errorDoneByEmail = matchedEmployee != null ? matchedEmployee.Email : ""
            }, JsonRequestBehavior.AllowGet);
        }

        private List<AuditCheckModel> GetAuditChecks(string orderNumber, int taskId, int crnId)
        {
            EnsureDefaultAuditChecksSeeded();
            var instructions = new List<AuditCheckModel>();
            var allAuditCheckItems = new List<AuditCheck>();

            var onlyOfficeAuditChecks = db.AuditChecks.Where(x => x.AuditCheckCrns.Any(ct => ct.CrnId == crnId) && !x.AuditCheckTasks.Any()).ToList();
            var onlyTaskAuditChecks = db.AuditChecks.Where(x => !x.AuditCheckCrns.Any() && x.AuditCheckTasks.Any(ct => ct.TaskId == taskId)).ToList();
            var officeTaskAuditChecks = db.AuditChecks.Where(x => x.AuditCheckCrns.Any(ct => ct.CrnId == crnId) && x.AuditCheckTasks.Any(ct => ct.TaskId == taskId)).ToList();
            var allAuditChecks = db.AuditChecks.Where(x => !x.AuditCheckCrns.Any() && !x.AuditCheckTasks.Any()).ToList();

            if (onlyOfficeAuditChecks.Any())
                allAuditCheckItems.AddRange(onlyOfficeAuditChecks);

            if (onlyTaskAuditChecks.Any())
                allAuditCheckItems.AddRange(onlyTaskAuditChecks);

            if (officeTaskAuditChecks.Any())
                allAuditCheckItems.AddRange(officeTaskAuditChecks);

            if (allAuditChecks.Any())
                allAuditCheckItems.AddRange(allAuditChecks);

            List<AuditCheck> notMatchedAuditChecks = new List<AuditCheck>();
            foreach (var orderNumberAuditCheck in allAuditCheckItems.Where(x => !string.IsNullOrEmpty(x.OrderNumberSeries)))
            {
                var stringPatterns = orderNumberAuditCheck.OrderNumberSeries.Split(',');
                var isMatch = false;
                foreach (var pattern in stringPatterns)
                {
                    if (pattern.StartsWith("*") && orderNumber.EndsWith(pattern.Substring(1)))
                    {
                        isMatch = true;
                    }
                    else if (pattern.EndsWith("*") && orderNumber.StartsWith(pattern.Substring(0, pattern.Length - 1)))
                    {
                        isMatch = true;
                    }
                }

                if (!isMatch)
                {
                    notMatchedAuditChecks.Add(orderNumberAuditCheck);
                }
            }

            foreach (var itemToRemore in notMatchedAuditChecks)
            {
                allAuditCheckItems.Remove(itemToRemore);
            }

            foreach (var item in allAuditCheckItems)
            {
                var checkModel = new AuditCheckModel();

                checkModel.Name = item.Name;

                if (!string.IsNullOrEmpty(item.AuditCheckValues))
                {
                    checkModel.AuditCheckValues = item.AuditCheckValues.Split('|').ToList();
                    checkModel.IsDropdownList = item.AuditCheckValues.Contains("|");
                }
                else
                {
                    checkModel.IsDropdownList = false;
                }
                checkModel.AuditCheckId = item.Id;

                instructions.Add(checkModel);
            }

            return instructions;
        }

        private void EnsureDefaultAuditChecksSeeded()
        {
            try
            {
                if (!db.AuditChecks.Any())
                {
                    var checksData = new List<Tuple<string, int>>
                    {
                        // Taxes (TaskId = 6)
                        Tuple.Create("Refer with Order Sheet (APN and Address)", 6),
                        Tuple.Create("Check Both Property Address in Prelim", 6),
                        Tuple.Create("Check APN Map Marking in Prelim", 6),
                        Tuple.Create("Check All Tax shown in Prelim with correct code", 6),
                        Tuple.Create("Check Amount and Typo in Prelim", 6),

                        // L&V (TaskId = 1)
                        Tuple.Create("Refer with Order Sheet and Tax Sheet (Owner Name)", 1),
                        Tuple.Create("Check Effective Date", 1),
                        Tuple.Create("Check All Deed in Title Point or Data Trace and Retrive", 1),
                        Tuple.Create("Check Transaction and check typos in Prelim", 1),
                        Tuple.Create("Check 24 month code and check typos in prelim", 1),
                        Tuple.Create("Vesting same Trust and LLC etc codes and typo in Prelim", 1),
                        Tuple.Create("Check Fee Type", 1),
                        Tuple.Create("Check Policy Type", 1),

                        // PI (TaskId = 2)
                        Tuple.Create("Refer with Order Sheet and Tax Sheet (Owner Name)", 2),
                        Tuple.Create("Check All Money Matters in Title Point or Data Trace and Retrive", 2),
                        Tuple.Create("Retrive DOT and all document Check codes and check typos in prelim", 2),
                        Tuple.Create("No Open DOT Run Grantor and Grantee search", 2),

                        // GI (TaskId = 3)
                        Tuple.Create("Refer with Order Sheet (Buyer and Seller names)", 3),
                        Tuple.Create("Check all deed and PI documents for name search", 3),
                        Tuple.Create("Check all names Direct hit and Possible hit", 3),
                        Tuple.Create("Check All Tax shown in Prelim with correct code", 3),
                        Tuple.Create("Check Amount and Typo in Prelim", 3),
                        Tuple.Create("Check all GI matters Typo in Prelim", 3),
                        Tuple.Create("LLC Entity name search", 3),
                        Tuple.Create("Grantor and Grantee search", 3),

                        // Starter (TaskId = 4)
                        Tuple.Create("Refer with PIQ Starter and AP Starter", 4),
                        Tuple.Create("Check PI in Title Point or Data Trace for starter documents", 4),
                        Tuple.Create("Check all codes and typos in Prelim", 4),
                        Tuple.Create("Check Chronological order entire prelim", 4)
                    };

                    foreach (var item in checksData)
                    {
                        var check = new AuditCheck
                        {
                            Name = item.Item1,
                            AuditCheckValues = "Yes|No"
                        };
                        db.AuditChecks.Add(check);
                        db.SaveChanges();

                        var checkTask = new AuditCheckTask
                        {
                            AuditCheckId = check.Id,
                            TaskId = item.Item2
                        };
                        db.AuditCheckTasks.Add(checkTask);
                    }
                    db.SaveChanges();
                }
            }
            catch (Exception)
            {
                // Fallback gracefully
            }
        }

        public ActionResult UserReport(DateTime? startDateTime, DateTime? endDateTime, string location, string groupName, int? crnId, string selectedOffices)
        {
            USERINFO userInfo = (USERINFO)Session["UserInfo"];
            if (userInfo == null)
            {
                return RedirectToAction("Login", "Account");
            }

            List<int> crnIds = new List<int>();

            if (!string.IsNullOrEmpty(selectedOffices))
            {
                foreach (var checkOfficeId in selectedOffices.Split(',').ToList())
                {
                    crnIds.Add(Convert.ToInt32(checkOfficeId));
                }
            }
            else if (string.IsNullOrEmpty(selectedOffices))
            {
                crnIds = (from crn in db.CRNs
                          join userCrn in db.UserCrns on crn.CRNID equals userCrn.CrnId
                          where userCrn.UserId == userInfo.USERID
                          select crn.CRNID).ToList();

            }

            List<UserReportViewModel> userReportItems = new List<UserReportViewModel>();

            if (startDateTime.HasValue && endDateTime.HasValue)
            {
                DateTime sDate = startDateTime.Value;
                DateTime eDate = endDateTime.Value.AddSeconds(59);

                var listUsers = GetAuditUsersQuery();

                if (!string.IsNullOrEmpty(location))
                {
                    listUsers = listUsers.Where(x => x.LOCATION.Equals(location));
                }

                foreach (var user in listUsers.ToList())
                {
                    UserReportViewModel userReportViewModel = new UserReportViewModel();

                    userReportViewModel.UserName = user.USERNAME;
                    userReportViewModel.Location = user.LOCATION;

                    // Taxes (TaskId = 6)
                    userReportViewModel.TaxesUpdatesCount = GetAuditTimeEntryQuerable(crnIds).Count(x => x.StartTime >= sDate && x.EndTime <= eDate && x.AuditTaskId == 6 && x.Audit.RequestTypeId == 1 && x.UserId == user.USERID);
                    userReportViewModel.TaxesDatedownsCount = GetAuditTimeEntryQuerable(crnIds).Count(x => x.StartTime >= sDate && x.EndTime <= eDate && x.AuditTaskId == 6 && x.Audit.RequestTypeId == 2 && x.UserId == user.USERID);
                    userReportViewModel.TaxesOtherCount = GetAuditTimeEntryQuerable(crnIds).Count(x => x.StartTime >= sDate && x.EndTime <= eDate && x.AuditTaskId == 6 && x.Audit.RequestTypeId == 4 && x.UserId == user.USERID);
                    userReportViewModel.TaxesCount = GetAuditTimeEntryQuerable(crnIds).Count(x => x.StartTime >= sDate && x.EndTime <= eDate && x.AuditTaskId == 6 && x.UserId == user.USERID);

                    // L&V (TaskId = 1)
                    userReportViewModel.LVUpdatesCount = GetAuditTimeEntryQuerable(crnIds).Count(x => x.StartTime >= sDate && x.EndTime <= eDate && x.AuditTaskId == 1 && x.Audit.RequestTypeId == 1 && x.UserId == user.USERID);
                    userReportViewModel.LVDatedownsCount = GetAuditTimeEntryQuerable(crnIds).Count(x => x.StartTime >= sDate && x.EndTime <= eDate && x.AuditTaskId == 1 && x.Audit.RequestTypeId == 2 && x.UserId == user.USERID);
                    userReportViewModel.LVOtherCount = GetAuditTimeEntryQuerable(crnIds).Count(x => x.StartTime >= sDate && x.EndTime <= eDate && x.AuditTaskId == 1 && x.Audit.RequestTypeId == 4 && x.UserId == user.USERID);
                    userReportViewModel.LVCount = GetAuditTimeEntryQuerable(crnIds).Count(x => x.StartTime >= sDate && x.EndTime <= eDate && x.AuditTaskId == 1 && x.UserId == user.USERID);

                    // PI (TaskId = 2)
                    userReportViewModel.PIUpdatesCount = GetAuditTimeEntryQuerable(crnIds).Count(x => x.StartTime >= sDate && x.EndTime <= eDate && x.AuditTaskId == 2 && x.Audit.RequestTypeId == 1 && x.UserId == user.USERID);
                    userReportViewModel.PIDatedownsCount = GetAuditTimeEntryQuerable(crnIds).Count(x => x.StartTime >= sDate && x.EndTime <= eDate && x.AuditTaskId == 2 && x.Audit.RequestTypeId == 2 && x.UserId == user.USERID);
                    userReportViewModel.PIOtherCount = GetAuditTimeEntryQuerable(crnIds).Count(x => x.StartTime >= sDate && x.EndTime <= eDate && x.AuditTaskId == 2 && x.Audit.RequestTypeId == 4 && x.UserId == user.USERID);
                    userReportViewModel.PICount = GetAuditTimeEntryQuerable(crnIds).Count(x => x.StartTime >= sDate && x.EndTime <= eDate && x.AuditTaskId == 2 && x.UserId == user.USERID);

                    // GI (TaskId = 3)
                    userReportViewModel.GIUpdatesCount = GetAuditTimeEntryQuerable(crnIds).Count(x => x.StartTime >= sDate && x.EndTime <= eDate && x.AuditTaskId == 3 && x.Audit.RequestTypeId == 1 && x.UserId == user.USERID);
                    userReportViewModel.GIDatedownsCount = GetAuditTimeEntryQuerable(crnIds).Count(x => x.StartTime >= sDate && x.EndTime <= eDate && x.AuditTaskId == 3 && x.Audit.RequestTypeId == 2 && x.UserId == user.USERID);
                    userReportViewModel.GIOtherCount = GetAuditTimeEntryQuerable(crnIds).Count(x => x.StartTime >= sDate && x.EndTime <= eDate && x.AuditTaskId == 3 && x.Audit.RequestTypeId == 4 && x.UserId == user.USERID);
                    userReportViewModel.GICount = GetAuditTimeEntryQuerable(crnIds).Count(x => x.StartTime >= sDate && x.EndTime <= eDate && x.AuditTaskId == 3 && x.UserId == user.USERID);

                    // Starter (TaskId = 4)
                    userReportViewModel.StarterUpdatesCount = GetAuditTimeEntryQuerable(crnIds).Count(x => x.StartTime >= sDate && x.EndTime <= eDate && x.AuditTaskId == 4 && x.Audit.RequestTypeId == 1 && x.UserId == user.USERID);
                    userReportViewModel.StarterDatedownsCount = GetAuditTimeEntryQuerable(crnIds).Count(x => x.StartTime >= sDate && x.EndTime <= eDate && x.AuditTaskId == 4 && x.Audit.RequestTypeId == 2 && x.UserId == user.USERID);
                    userReportViewModel.StarterOtherCount = GetAuditTimeEntryQuerable(crnIds).Count(x => x.StartTime >= sDate && x.EndTime <= eDate && x.AuditTaskId == 4 && x.Audit.RequestTypeId == 4 && x.UserId == user.USERID);
                    userReportViewModel.StarterCount = GetAuditTimeEntryQuerable(crnIds).Count(x => x.StartTime >= sDate && x.EndTime <= eDate && x.AuditTaskId == 4 && x.UserId == user.USERID);

                    // Audit Proofing (TaskId = 5)
                    userReportViewModel.NotesUpdatesCount = GetAuditTimeEntryQuerable(crnIds).Count(x => x.StartTime >= sDate && x.EndTime <= eDate && x.AuditTaskId == 5 && x.Audit.RequestTypeId == 1 && x.UserId == user.USERID);
                    userReportViewModel.NotesDatedownsCount = GetAuditTimeEntryQuerable(crnIds).Count(x => x.StartTime >= sDate && x.EndTime <= eDate && x.AuditTaskId == 5 && x.Audit.RequestTypeId == 2 && x.UserId == user.USERID);
                    userReportViewModel.NotesOtherCount = GetAuditTimeEntryQuerable(crnIds).Count(x => x.StartTime >= sDate && x.EndTime <= eDate && x.AuditTaskId == 5 && x.Audit.RequestTypeId == 4 && x.UserId == user.USERID);
                    userReportViewModel.NotesCount = GetAuditTimeEntryQuerable(crnIds).Count(x => x.StartTime >= sDate && x.EndTime <= eDate && x.AuditTaskId == 5 && x.UserId == user.USERID);

                    // Overall Totals
                    userReportViewModel.AuditUpdatesCount = userReportViewModel.TaxesUpdatesCount + userReportViewModel.LVUpdatesCount + userReportViewModel.PIUpdatesCount + userReportViewModel.GIUpdatesCount + userReportViewModel.StarterUpdatesCount + userReportViewModel.NotesUpdatesCount;
                    userReportViewModel.AuditDatedownsCount = userReportViewModel.TaxesDatedownsCount + userReportViewModel.LVDatedownsCount + userReportViewModel.PIDatedownsCount + userReportViewModel.GIDatedownsCount + userReportViewModel.StarterDatedownsCount + userReportViewModel.NotesDatedownsCount;
                    userReportViewModel.AuditOtherCount = userReportViewModel.TaxesOtherCount + userReportViewModel.LVOtherCount + userReportViewModel.PIOtherCount + userReportViewModel.GIOtherCount + userReportViewModel.StarterOtherCount + userReportViewModel.NotesOtherCount;
                    userReportViewModel.AuditCount = userReportViewModel.TaxesCount + userReportViewModel.LVCount + userReportViewModel.PICount + userReportViewModel.GICount + userReportViewModel.StarterCount + userReportViewModel.NotesCount;

                    userReportItems.Add(userReportViewModel);
                }
            }

            SetOfficeFields(userInfo);
            ViewBag.Offices = db.CRNs.Where(x => x.IsVisibleInMainApplication == true).ToList();

            return View(userReportItems);
        }

        private IQueryable<AuditTimeEntry> GetAuditTimeEntryQuerable(List<int> crnIds)
        {
            var querableRecordsSet = db.AuditTimeEntries.AsQueryable();

            if (crnIds.Any())
            {
                querableRecordsSet = querableRecordsSet.Where(x => crnIds.Contains(x.Audit.CrnId));
            }

            return querableRecordsSet;
        }


        public ActionResult HourTasks()
        {
            USERINFO userInfo = (USERINFO)Session["UserInfo"];

            if (userInfo == null)
            {
                return RedirectToAction("Login", "Account");
            }

            SetOfficeFields(userInfo);
            ViewBag.Offices = db.CRNs.Where(x => x.IsVisibleInMainApplication == true).ToList();
            ViewBag.TaskId = new SelectList(db.AuditTasks.OrderBy(x => x.SortOrder), "Id", "Name");
            return View();
        }

        public JsonResult GetHourlyTaskdOrders(DateTime? startDateTime, DateTime? endDateTime, string location, int? taskId, string groupName, int? crnId, string selectedOffices)
        {
            USERINFO userInfo = (USERINFO)Session["UserInfo"];

            List<int> crnIds = new List<int>();

            if (!string.IsNullOrEmpty(selectedOffices))
            {
                foreach (var checkOfficeId in selectedOffices.Split(',').ToList())
                {
                    crnIds.Add(Convert.ToInt32(checkOfficeId));
                }
            }
            else if (string.IsNullOrEmpty(selectedOffices))
            {
                crnIds = (from crn in db.CRNs
                          join userCrn in db.UserCrns on crn.CRNID equals userCrn.CrnId
                          where userCrn.UserId == userInfo.USERID
                          select crn.CRNID).ToList();

            }

            if (!startDateTime.HasValue || !endDateTime.HasValue || string.IsNullOrEmpty(location))
            {
                return null;
            }

            if ((endDateTime.Value - startDateTime.Value).Days > 12)
            {
                return null;
            }

            DateTime loopDate = startDateTime.Value;

            var allTasks = taskId.HasValue ? db.AuditTasks.Where(x => x.Id == taskId.Value).OrderBy(x => x.SortOrder).ToList() : db.AuditTasks.OrderBy(x => x.SortOrder).ToList();
            var allTypes = db.AuditRequestTypes.ToList();
            var auditUsersQuery = GetAuditUsersQuery();
            var userIds = location == "ALL"
                ? auditUsersQuery.Select(x => x.USERID).ToList()
                : auditUsersQuery.Where(x => x.LOCATION.Equals(location)).Select(x => x.USERID).ToList();

            var allTimeEntriesQuerable = db.AuditTimeEntries.Where(y => y.EndTime >= loopDate && y.EndTime <= endDateTime.Value && userIds.Contains(y.UserId));

            if (crnIds.Any())
            {
                allTimeEntriesQuerable = allTimeEntriesQuerable.Where(x => crnIds.Contains(x.Audit.CrnId));
            }

            var allTimeEntries = allTimeEntriesQuerable.ToList();

            List<string> rowItems = new List<string>();
            foreach (var task in allTasks)
            {
                foreach (var type in allTypes)
                {
                    List<string> propertyTokens = new List<string>();

                    propertyTokens.Add(string.Format("\"Task\":\"{0}\"", task.Name));
                    propertyTokens.Add(string.Format("\"Location\":\"{0}\"", location));
                    propertyTokens.Add(string.Format("\"Product Type\":\"{0}\"", type.Name));
                    while (loopDate < endDateTime.Value)
                    {
                        var addOneHour = loopDate.AddHours(1);

                        var count = allTimeEntries.Count(y => y.EndTime >= loopDate && y.EndTime < addOneHour && y.AuditTaskId == task.Id && y.Audit.RequestTypeId == type.Id);

                        propertyTokens.Add(string.Format("\"{0}\":\"{1}\"", loopDate.ToString("hh''tt") + "-" + addOneHour.ToString("hh''tt"), count));
                        loopDate = addOneHour;
                    }

                    var taskTotal = allTimeEntries.Count(y => y.EndTime >= startDateTime.Value && y.EndTime <= loopDate && y.AuditTaskId == task.Id && y.Audit.RequestTypeId == type.Id);
                    propertyTokens.Add(string.Format("\"{0}\":\"{1}\"", "Total", taskTotal));
                    loopDate = startDateTime.Value;

                    rowItems.Add("{" + string.Join(",", propertyTokens) + "}");
                }
            }

            return new JsonResult()
            {
                Data = "[" + string.Join(",", rowItems) + "]",
                JsonRequestBehavior = JsonRequestBehavior.AllowGet
            };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                db.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    public class AuditUiFilter
    {
        public int? CrnId
        {
            get; set;
        }

        public int? TaskId
        {
            get; set;
        }

        public int? RequestTypeId
        {
            get; set;
        }
    }

    public class RejectOrderInfo
    {
        public int SerialNumber { get; set; }

        public string OrderNo { get; set; }

        public string OfficeName { get; set; }

        public string OrderType { get; set; }

        public string RecievedDateTime { get; set; }

        public string RejectedBy { get; set; }

        public string RejectedDateTime { get; set; }

        public string Reason { get; set; }
    }

    public class OrderCompletedInfo
    {
        public int SerialNumber { get; set; }
        public string OrderNo { get; set; }
        public string OfficeName { get; set; }
        public string OrderType { get; set; }
        public string UploadedBy { get; set; }
        public string RecievedDateTime { get; set; }
        public string UploadDateTime { get; set; }
    }

    public class OrderUploadViewModel
    {
        public List<OrderUploadModel> Items { get; set; }

        public bool AnyErrors { get; set; }
    }

    public class OrderUploadModel
    {
        public string Message { get; set; }
        public string OrderNumber { get; set; }
        public string Customer { get; set; }
        public string SenderEmailAddress { get; set; }
        public string ProductType { get; set; }
        public string RequestBy { get; set; }
        public string ClientInstructions { get; set; }
        public string County { get; set; }
        public string ReceivedDateTime { get; set; }
        public string FileName { get; set; }
    }

    public class RushOrderReportViewModel
    {
        public string OfficeName { get; set; }
        public int CrnId { get; set; }
        public int Count { get; set; }
    }
    public class Rush
    {
        public Rush(bool key, string value)
        {
            Key = key;
            Value = value;
        }

        public bool Key { get; set; }
        public string Value { get; set; }
    }

    public class AuditError
    {
        public int TaskId { get; set; }
        public int SelectedCategory { get; set; }
        public string SelectedCategoryName { get; set; }
        public List<AuditErrorTypeLite> ErrorTypes { get; set; }
        public List<int> SelectedType { get; set; }
        public string ErrorDoneBy { get; set; }
        public int? ErrorDoneById { get; set; }
        public string ErrorDoneByEmail { get; set; }
        public string Comments { get; set; }
        public bool IsCritical { get; set; }

        public string TaskName { get; set; }
    }

    public class SaveTaskErrorsModel
    {
        public int AuditId { get; set; }
        public List<TaskErrorEntryDto> Tasks { get; set; }
    }

    public class TaskErrorEntryDto
    {
        public int TaskId { get; set; }
        public string OrderErrorJson { get; set; }
        public bool HasErrors { get; set; }
    }

    public class TitleOrderReportDto
    {
        public int Id { get; set; }
        public string OrderNo { get; set; }
        public int? TitleOrderProductSubTypeId { get; set; }
        public string SubTypeName { get; set; }
        public string SearchingDoneBy { get; set; }
        public string ExaminingDoneBy { get; set; }
        public string StarterCodeDoneBy { get; set; }
        public string AuditDoneBy { get; set; }
        public string TypingDoneBy { get; set; }
        public string ProofingDoneBy { get; set; }
        public int? MoreThanCodeValue { get; set; }
    }

    public class TaskEmployeeDto
    {
        public string Name { get; set; }
        public int? UserId { get; set; }
        public string Email { get; set; }
        public string Location { get; set; }
    }

    public class TitleOrderRawDto
    {
        public string SearchingDoneBy { get; set; }
        public int? SearchingDoneByUserId { get; set; }
        public string SearchingFullName { get; set; }
        public string SearchingEmail { get; set; }
        public string SearchingLocation { get; set; }

        public string ExaminingDoneBy { get; set; }
        public int? ExaminingDoneByUserId { get; set; }
        public string ExaminingFullName { get; set; }
        public string ExaminingEmail { get; set; }
        public string ExaminingLocation { get; set; }

        public string StarterCodeDoneBy { get; set; }
        public int? StarterCodeDoneByUserId { get; set; }
        public string StarterCodeFullName { get; set; }
        public string StarterCodeEmail { get; set; }
        public string StarterCodeLocation { get; set; }

        public string AuditDoneBy { get; set; }
        public int? AuditDoneByUserId { get; set; }
        public string AuditFullName { get; set; }
        public string AuditEmail { get; set; }
        public string AuditLocation { get; set; }

        public string TypingDoneBy { get; set; }
        public int? TypingDoneByUserId { get; set; }
        public string TypingFullName { get; set; }
        public string TypingEmail { get; set; }
        public string TypingLocation { get; set; }

        public string ProofingDoneBy { get; set; }
        public int? ProofingDoneByUserId { get; set; }
        public string ProofingFullName { get; set; }
        public string ProofingEmail { get; set; }
        public string ProofingLocation { get; set; }

        public string QCDoneBy { get; set; }
        public int? QCDoneByUserId { get; set; }
        public string QCFullName { get; set; }
        public string QCEmail { get; set; }
        public string QCLocation { get; set; }
    }

    public class AuditErrorTypeLite
    {
        public int Id { get; set; }
        public string Name { get; set; }

        public string IsCriticalText { get; set; }
    }
}
