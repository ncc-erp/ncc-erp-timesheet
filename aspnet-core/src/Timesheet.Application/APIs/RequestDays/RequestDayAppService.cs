using Abp.Application.Services.Dto;
using Abp.Authorization;
using Abp.BackgroundJobs;
using Abp.Collections.Extensions;
using Abp.Configuration;
using Abp.Linq.Extensions;
using Abp.Logging;
using Abp.UI;
using Castle.Core.Logging;
using MassTransit.Initializers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Ncc;
using Ncc.Authorization.Users;
using Ncc.Configuration;
using Ncc.Entities;
using Ncc.IoC;
using Ncc.Net.MimeTypes;
using OfficeOpenXml;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Dynamic.Core;
using System.Linq.Expressions;
using System.Text;
using System.Threading.Tasks;
using Timesheet.APIs.MyAbsenceDays.Dto;
using Timesheet.APIs.RequestDays.Dto;
using Timesheet.BackgroundJob;
using Timesheet.DataExport;
using Timesheet.DomainServices;
using Timesheet.DomainServices.Dto;
using Timesheet.Entities;
using Timesheet.Extension;
using Timesheet.Services.Komu;
using Timesheet.Services.Mezon;
using Timesheet.Services.W2;
using Timesheet.Uitls;
using static Ncc.Entities.Enum.StatusEnum;

namespace Timesheet.APIs.RequestDays
{
    [AbpAuthorize]
    public class RequestDayAppService : AppServiceBase
    {
        private readonly IBackgroundJobManager _backgroundJobManager;
        private readonly ITimekeepingServices _timeKeepingService;
        private readonly KomuService _komuService;
        public readonly IApproveRequestOffServices _approveRequestOffServices;
        private readonly IW2Service _w2Service;
        private readonly string TemplateFolder = Path.Combine("wwwroot", "template");
        private readonly MezonService _mezonService;
        private readonly ICommonServices _commonServices;
        public RequestDayAppService(IBackgroundJobManager backgroundJobManager, KomuService komuService,
            ITimekeepingServices timeKeepingService, IWorkScope workScope, IApproveRequestOffServices approveRequestOffServices,
            IW2Service w2Service, MezonService mezonService, ICommonServices commonServices) : base(workScope)
        {
            _backgroundJobManager = backgroundJobManager;
            _timeKeepingService = timeKeepingService;
            _komuService = komuService;
            _approveRequestOffServices = approveRequestOffServices;
            _w2Service = w2Service;
            _mezonService = mezonService;
            _commonServices = commonServices;
        }

        [HttpPost]
        [AbpAuthorize(Ncc.Authorization.PermissionNames.AbsenceDayByProject_View, Ncc.Authorization.PermissionNames.AbsenceDayByProject_ViewByBranch)]
        public async Task<List<GetRequestDto>> GetAllRequest(InputRequestDto input)
        {
            var isViewProject = await IsGrantedAsync(Ncc.Authorization.PermissionNames.AbsenceDayByProject_View);
            var isViewBranch = await IsGrantedAsync(Ncc.Authorization.PermissionNames.AbsenceDayByProject_ViewByBranch);
            var projectPMs = await WorkScope.GetAll<ProjectUser>()
                .Where(s => s.UserId == AbpSession.UserId)
                .Where(s => s.Project.Status == ProjectStatus.Active)
                .Where(s => s.Type == ProjectUserType.PM)
                .Select(s => s.ProjectId)
                .ToListAsync();

            var branchIdByPM = await WorkScope.GetAll<User>()
                .Where(s => s.Id == AbpSession.UserId)
                .Select(s => s.BranchId).FirstOrDefaultAsync();

            if (input.projectIds.Except(projectPMs).Count() > 0)
            {
                throw new UserFriendlyException(string.Format("You aren't the PM of the selected project"));
            }

            var projectMember = await WorkScope.GetAll<ProjectUser>().Where(s => input.projectIds.Contains(s.ProjectId))
                .Where(s => s.Type != ProjectUserType.DeActive)
                .Select(s => s.UserId).Distinct().ToListAsync();

            RequestStatus[] arrayAbsenceStatus = new RequestStatus[] { RequestStatus.Pending, RequestStatus.Pending, RequestStatus.Approved, RequestStatus.Rejected };

            IQueryable<GetRequestDto> query;
            var predicate = PredicateBuilder.New<AbsenceDayDetail>();
            if (input.projectIds.Any())
            {
                if (!isViewProject)
                {
                    predicate.And(s => s.Request.User.BranchId == branchIdByPM && projectMember.Contains(s.Request.UserId));
                }
                else
                {
                    predicate.And(s => projectMember.Contains(s.Request.UserId));
                }
            }
            else if (isViewBranch)
            {
                predicate.And(s => s.Request.User.BranchId == branchIdByPM);
            }
            else
            {
                predicate.And(s => projectMember.Contains(s.Request.UserId));
            }

            query = WorkScope.All<AbsenceDayDetail>()
                .Where(s => s.DateAt >= input.startDate)
                .Where(s => s.DateAt <= input.endDate)
                .Where(s => !input.status.HasValue || input.status.Value < 0 ||
                            (input.status.Value == 0 ? (s.Request.Status == RequestStatus.Pending || s.Request.Status == RequestStatus.Approved) :
                            s.Request.Status == arrayAbsenceStatus[input.status.Value]))
                .Where(s => !input.type.HasValue || input.type.Value < 0 || s.Request.Type == input.type.Value)
                .WhereIf(input.dayType.HasValue && input.dayType.Value > 0, s => s.DateType == input.dayType.Value)
                .Where(s => string.IsNullOrWhiteSpace(input.name) || s.Request.User.EmailAddress.Contains(input.name))
                .Where(predicate)
                .Where(s => input.dayOffTypeId < 0 || s.Request.DayOffTypeId == input.dayOffTypeId)
                .Select(s => new GetRequestDto
                {
                    Id = s.Request.Id,
                    UserId = s.Request.UserId,
                    AvatarPath = s.Request.User.AvatarPath,
                    Sex = s.Request.User.Sex,
                    FullName = s.Request.User.FullName,
                    Name = s.Request.User.Name,
                    //Level = s.Request.User.Level,
                    Type = s.Request.User.Type,
                    DateAt = s.DateAt,
                    DateType = s.DateType,
                    DayOffName = s.Request.DayOffType.Name,
                    Hour = s.Hour,
                    Reason = s.Request.Reason,
                    Status = s.Request.Status,
                    ShortName = s.Request.User.Name,
                    LeavedayType = s.Request.Type,
                    BranchDisplayName = s.Request.User.Branch.DisplayName,
                    BranchColor = s.Request.User.Branch.Color,
                    AbsenceTime = s.AbsenceTime,
                    CreateTime = s.CreationTime
                });

            var res = await query.ToListAsync();

            var dictUserProjectInfos = await DictUserProjectInfos(res.Select(s => s.UserId));

            res.ForEach(s =>
            {
                s.ProjectInfos = dictUserProjectInfos.ContainsKey(s.UserId) ? dictUserProjectInfos[s.UserId] : default;
            });

            return res;
        }

        //TODO: test GetAllRequestForUser funtion
        [HttpPost]
        public async Task<List<GetRequestDto>> GetAllRequestForUser(InputRequestDto input)
        {
            var isViewBranch = await IsGrantedAsync(Ncc.Authorization.PermissionNames.AbsenceDayByProject_ViewByBranch);

            var branchIdByPM = await WorkScope.GetAll<User>()
                .Where(s => s.Id == AbpSession.UserId)
                .Select(s => s.BranchId).FirstOrDefaultAsync();

            var activeMemberIds = await WorkScope.GetAll<ProjectUser>()
                .Where(s => input.projectIds.Contains(s.ProjectId))
                .Where(s => s.Type != ProjectUserType.DeActive)
                .Select(s => s.UserId).Distinct().ToListAsync();

            RequestStatus[] arrayAbsenceStatus = new RequestStatus[] { RequestStatus.Pending, RequestStatus.Pending, RequestStatus.Approved, RequestStatus.Rejected };

            var qUser = WorkScope.All<User>().Select(s => new
            {
                s.Id,
                s.FullName,
                s.EmailAddress
            });

            var predicate = PredicateBuilder.New<AbsenceDayDetail>();
            if (isViewBranch)
            {
                if (input.projectIds.Count() > 0)
                    predicate.And(s => (s.Request.User.BranchId == branchIdByPM && activeMemberIds.Contains(s.Request.UserId)) || activeMemberIds.Contains(s.Request.UserId));
                else
                    predicate.And(s => s.Request.User.BranchId == branchIdByPM || activeMemberIds.Contains(s.Request.UserId));
            }
            else
            {
                predicate.And(s => activeMemberIds.Contains(s.Request.UserId));
            }

            IQueryable<GetRequestDto> query = from s in WorkScope.GetAll<AbsenceDayDetail>()
                  .Where(s => s.DateAt >= input.startDate)
                  .Where(s => s.DateAt.Date <= input.endDate)
                  .Where(predicate)
                  .Where(s => !input.status.HasValue || input.status.Value < 0 ||
                           (input.status.Value == 0 ? (s.Request.Status == RequestStatus.Pending || s.Request.Status == RequestStatus.Approved) :
                           s.Request.Status == arrayAbsenceStatus[input.status.Value]))
                  .Where(s => !input.type.HasValue || input.type.Value < 0 || s.Request.Type == input.type.Value)
                  .WhereIf(input.dayType.HasValue && input.dayType.Value > 0, s => s.DateType == input.dayType.Value)
                  .WhereIf(input.BranchId.HasValue, s => s.Request.User.BranchId == input.BranchId)
                  .Where(s => string.IsNullOrWhiteSpace(input.name) || s.Request.User.EmailAddress.Contains(input.name))
                  .Where(s => input.dayOffTypeId < 0 || s.Request.DayOffTypeId == input.dayOffTypeId)

                                              join u in qUser on s.Request.LastModifierUserId equals u.Id into updatedUser
                                              join cu in qUser on s.CreatorUserId equals cu.Id into cuu
                                              select new GetRequestDto
                                              {
                                                  Id = s.Request.Id,
                                                  UserId = s.Request.UserId,
                                                  AvatarPath = s.Request.User.AvatarPath,
                                                  Sex = s.Request.User.Sex,
                                                  FullName = s.Request.User.FullName,
                                                  Name = s.Request.User.Name,
                                                  EmailAddress = s.Request.User.EmailAddress,
                                                  //Level = s.Request.User.Level,
                                                  Type = s.Request.User.Type,
                                                  DateAt = s.DateAt,
                                                  DateType = s.DateType,
                                                  DayOffName = s.Request.DayOffType.Name,
                                                  Hour = s.Hour,
                                                  Status = s.Request.Status,
                                                  ShortName = s.Request.User.Name,
                                                  LeavedayType = s.Request.Type,
                                                  BranchDisplayName = s.Request.User.Branch.DisplayName,
                                                  BranchColor = s.Request.User.Branch.Color,
                                                  AbsenceTime = s.AbsenceTime,
                                                  CreateTime = s.CreationTime,
                                                  CreateBy = cuu.Select(x => x.FullName).FirstOrDefault(),
                                                  LastModificationTime = s.Request.LastModificationTime,
                                                  LastModifierUserName = updatedUser.Select(x => x.FullName).FirstOrDefault(),
                                              };



            var res = await query.ToListAsync();

            var dictUserProjectInfos = await DictUserProjectInfos(res.Select(s => s.UserId));

            res.ForEach(s =>
            {
                s.ProjectInfos = dictUserProjectInfos.ContainsKey(s.UserId) ? dictUserProjectInfos[s.UserId] : default;
            });

            return res;
        }
        public async Task<Dictionary<long, List<ProjectInfoDto>>> DictUserProjectInfos(IEnumerable<long> userIds)
        {
            var projectIds = WorkScope.GetAll<ProjectUser>()
                                     .Where(s => userIds.Contains(s.UserId))
                                     .Where(p => !p.Project.isAllUserBelongTo)
                                     .Select(s => s.ProjectId)
                                     .Distinct()
                                     .ToList();

            var userProject = WorkScope.GetAll<ProjectUser>()
                                       .Where(s => projectIds.Contains(s.ProjectId))
                                       .Where(s => s.Type != ProjectUserType.DeActive)
                                       .Where(s => s.Project.Status == ProjectStatus.Active)
                                       .Select(s => new
                                       {
                                           s.UserId,
                                           s.ProjectId,
                                           s.Type,
                                           ProjectName = s.Project.Name,
                                           ProjectCode = s.Project.Code,
                                           UserName = s.User.FullName,
                                           s.User.EmailAddress,
                                       });

            var projectAndPMs = userProject.Where(s => s.Type == ProjectUserType.PM)
                                           .Select(s => new
                                           {
                                               s.UserId,
                                               s.UserName,
                                               s.EmailAddress,
                                               s.ProjectId
                                           })
                                           .GroupBy(s => s.ProjectId)
                                           .Select(s => new
                                           {
                                               ProjectId = s.Key,
                                               PMs = s.Select(x => new PmInfoDto
                                               {
                                                   PmId = x.UserId,
                                                   PmEmailAddress = x.EmailAddress,
                                                   PmFullName = x.UserName
                                               })

                                           });
            return await userProject.Where(s => userIds.Contains(s.UserId))
                .GroupBy(s => s.UserId)
                .ToDictionaryAsync(s => s.Key,
                s => s.Select(x => new ProjectInfoDto
                {
                    ProjectId = x.ProjectId,
                    ProjectCode = x.ProjectCode,
                    ProjectName = x.ProjectName,
                    Pms = projectAndPMs.Where(p => p.ProjectId == x.ProjectId)
                                            .Select(p => p.PMs.ToList())
                                            .FirstOrDefault()
                }).ToList()
                );
        }

        private async Task<NotifyUserInfoDto> getNotifyUserInfoDto(long userId)
        {
            return await WorkScope.GetAll<User>().Where(s => s.Id == userId)
                .Select(user => new NotifyUserInfoDto
                {
                    Branch = user.BranchOld,
                    EmailAddress = user.EmailAddress,
                    FullName = user.FullName,
                    KomuUserId = user.KomuUserId,
                    Type = user.Type,
                    UserId = user.Id,
                    BranchDisplayName = user.Branch.DisplayName,
                }).FirstOrDefaultAsync();
        }

        [AbpAuthorize(Ncc.Authorization.PermissionNames.MyAbsenceDay_SendRequest)]
        public async Task<MyRequestDto> SubmitToPending(MyRequestDto input)
        {
            var userId = AbpSession.UserId.Value;

            var user = await WorkScope.GetAll<User>()
               .Where(s => s.Id == userId)
               .Select(s => new
               {
                   NotiUserInfo = new NotifyUserInfoDto
                   {
                       Branch = s.BranchOld,
                       EmailAddress = s.EmailAddress,
                       FullName = s.FullName,
                       Type = s.Type,
                       KomuUserId = s.KomuUserId,
                       UserId = s.Id,
                       BranchDisplayName = s.Branch.DisplayName
                   },
                   MorningWorking = s.MorningWorking.HasValue ? s.MorningWorking.Value : 3.5,
                   AfternoonWorking = s.AfternoonWorking.HasValue ? s.AfternoonWorking.Value : 4.5,
               }).FirstOrDefaultAsync();


            var allowInternToWorkRemote = await SettingManager.GetSettingValueAsync(AppSettingNames.AllowInternToWorkRemote);

            if (allowInternToWorkRemote != "true" && user.NotiUserInfo.Type == Usertype.Internship && input.Type == RequestType.Remote)
            {
                throw new UserFriendlyException("Intern is not allowêd to work REMOTE at this time");
            }

            var allowProbationToWorkRemote = await SettingManager.GetSettingValueAsync(AppSettingNames.AllowProbationToWorkRemote);

            if (allowProbationToWorkRemote != "true" && user.NotiUserInfo.Type == Usertype.ProbationaryStaff && input.Type == RequestType.Remote)
            {
                throw new UserFriendlyException("Probation is not allowed to work REMOTE at this time");
            }

            var requestDateAts = input.Absences.Select(s => s.DateAt.Date).ToList();
            var dbRequests = await WorkScope.GetAll<AbsenceDayDetail>()
                .Where(s => s.Request.UserId == userId)
                .Select(s => new { Detail = s, s.Request })
                .ToListAsync();

            var dbPendingOrApprovedDateAts = dbRequests.Where(s => s.Request.Status != RequestStatus.Rejected)
                .Select(s => s.Detail.DateAt.Date).ToList();

            var isAlreadyExist = input.Absences.Any(s => dbPendingOrApprovedDateAts.Contains(s.DateAt));
            if (isAlreadyExist)
            {
                throw new UserFriendlyException("Some Date in the request already exist in DB. Refresh to load new data.");
            }

            var requester = user.NotiUserInfo;

            await validateOffType(input, requester.Type);

            var setDayOffSetting = WorkScope.GetAll<DayOffSetting>()
                .Select(s => s.DayOff.Date)
                .ToHashSet();

            int MAX_ALLOW_REMOTE_DAY = 2;

            int.TryParse(await SettingManager.GetSettingValueAsync(AppSettingNames.WFHSetting), out MAX_ALLOW_REMOTE_DAY);

            var mapDateAtToRequestCount = new Dictionary<DateTime, int>();

            foreach (var abs in input.Absences)
            {
                if (setDayOffSetting.Contains(abs.DateAt))
                {
                    throw new UserFriendlyException(string.Format("{0} is not a working day.", DateTimeUtils.ToString(abs.DateAt)));
                }
                //insert absence day request
                var absencedayRequest = new AbsenceDayRequest
                {
                    UserId = userId,
                    DayOffTypeId = input.DayOffTypeId,
                    Type = input.Type,
                    Reason = input.Reason,
                    Status = RequestStatus.Pending
                };
                if (abs.DateType == DayType.Custom && (abs.Hour >= 7.5 || abs.Hour <= 0))
                {
                    throw new UserFriendlyException(string.Format("You can't submit absence hour > 7.5h  or absence hour = 0h "));
                }

                //insert absence day detail
                var absenceDayDetail = new AbsenceDayDetail
                {
                    RequestId = 0,
                    DateAt = abs.DateAt,
                    DateType = abs.DateType,
                    Hour = abs.Hour,
                    AbsenceTime = abs.AbsenceTime
                };

                if (abs.DateType != DayType.Custom)
                {
                    if (abs.DateType == DayType.Fullday) absenceDayDetail.Hour = 8;
                    else if (abs.DateType == DayType.Morning)
                    {
                        absenceDayDetail.Hour = user.MorningWorking;
                    }
                    else
                    {
                        absenceDayDetail.Hour = user.AfternoonWorking;
                    }
                }

                //Check is Rejected
                var rejectedAbsDetail = dbRequests.Where(s => s.Detail.DateAt.Date == abs.DateAt.Date)
                    .Where(s => s.Request.Status == RequestStatus.Rejected)
                    .Select(s => s.Detail)
                    .FirstOrDefault();

                if (rejectedAbsDetail != null)
                {
                    await WorkScope.GetRepo<AbsenceDayRequest>().DeleteAsync(rejectedAbsDetail.RequestId);
                    await WorkScope.GetRepo<AbsenceDayDetail>().DeleteAsync(rejectedAbsDetail.Id);
                }

                if (input.Type == RequestType.Remote)
                {
                    var monday = DateTimeUtils.FirstDayOfWeek(abs.DateAt);
                    var numberRemoteDayInWeek = 0;
                    if (mapDateAtToRequestCount.ContainsKey(monday))
                    {
                        numberRemoteDayInWeek = mapDateAtToRequestCount[monday];
                    }
                    else
                    {
                        numberRemoteDayInWeek = CountRemoteDayOfUserInWeek(abs.DateAt, userId);
                        mapDateAtToRequestCount.Add(monday, numberRemoteDayInWeek);
                    }

                    if (numberRemoteDayInWeek >= MAX_ALLOW_REMOTE_DAY)
                    {
                        absencedayRequest.Status = RequestStatus.Rejected;
                    }
                    else
                    {
                        mapDateAtToRequestCount[monday] = numberRemoteDayInWeek + 1;
                    }
                }
                var requestId = await WorkScope.InsertAndGetIdAsync(absencedayRequest);
                absenceDayDetail.RequestId = requestId;

                await WorkScope.InsertAsync(absenceDayDetail);
                CurrentUnitOfWork.SaveChanges();
                //if (input.Type == RequestType.Off)
                //{
                //    await processTimekeepingForRequestOff(requestUser, abs);
                //}
                abs.Status = absencedayRequest.Status;
            }

            await notify(requester, input);
            return input;
        }

        [AbpAuthorize(Ncc.Authorization.PermissionNames.MyAbsenceDay_SendRequest)]
        public async Task<MyRequestDto> SubmitToPendingNew(MyRequestDto input)
        {
            var userId = AbpSession.UserId.Value;
            var requester = GetSessionUserInfoDto();

            return await ProcessSubmitToPendingNew(input, userId, requester);
        }

        public async Task<MyRequestDto> ProcessSubmitToPendingNew(MyRequestDto input, long userId, NotifyUserInfoDto requester)
        {
            if (input.Type == RequestType.Off && input.Absences.Any(s => s.DateType == DayType.Custom))
            {
                throw new UserFriendlyException("Cannot send tardiness/early requests!");
            }

            var timesCanLateAndEarlyInMonth = await SettingManager.GetSettingValueAsync(AppSettingNames.TimesCanLateAndEarlyInMonth);

            var timesCanLateAndEarlyInWeek = await SettingManager.GetSettingValueAsync(AppSettingNames.TimesCanLateAndEarlyInWeek);

            if (string.IsNullOrWhiteSpace(input.Reason))
            {
                throw new UserFriendlyException("Reason is require!");
            }

            if (requester.WorkMode == WorkMode.Office && input.Type == RequestType.WorkAtOffice)
            {
                throw new UserFriendlyException("Office users cannot submit Work at Office requests.");
            }

            if (requester.WorkMode == WorkMode.WFH && input.Type == RequestType.Remote)
            {
                throw new UserFriendlyException("WFH users cannot submit Remote requests.");
            }

            int MAX_ALLOW_REMOTE_DAY = 0;
            int penaltyDays = 0;
            int wfhMaxOffice = 1;
            int wfhDaysInAdvance = 7;

            if (input.Type == RequestType.Remote)
            {
                var allowInternToWorkRemote = await SettingManager.GetSettingValueAsync(AppSettingNames.AllowInternToWorkRemote);
                if (allowInternToWorkRemote != "true" && requester.Type == Usertype.Internship)
                {
                    throw new UserFriendlyException("Intern is not allowed to work REMOTE at this time");
                }

                var allowProbationToWorkRemote = await SettingManager.GetSettingValueAsync(AppSettingNames.AllowProbationToWorkRemote);
                if (allowProbationToWorkRemote != "true" && requester.Type == Usertype.ProbationaryStaff)
                {
                    throw new UserFriendlyException("Probation is not allowed to work REMOTE at this time");
                }

                var wfhSettingStr = await SettingManager.GetSettingValueAsync(AppSettingNames.WFHSetting);

                bool isFullyRemote = await WorkScope.GetAll<UserWhitelist>()
                    .Where(uw => uw.UserId == userId && !uw.IsDeleted)
                    .AnyAsync(uw => uw.WhitelistSystem.Type == WhitelistType.FullyRemote && uw.WhitelistSystem.IsActive);

                int officeMaxRemoteSetting = int.TryParse(wfhSettingStr, out var days) ? days : 1;
                int wfhSettingDays = isFullyRemote ? 5 : officeMaxRemoteSetting;

                var remoteBlacklistInfo = await WorkScope.GetAll<RemoteBlacklist>()
                    .Where(b => b.UserId == userId && !b.IsDeleted)
                    .Select(b => new { b.PenaltyDays })
                    .FirstOrDefaultAsync();

                penaltyDays = remoteBlacklistInfo?.PenaltyDays ?? 0;
                MAX_ALLOW_REMOTE_DAY = Math.Max(0, wfhSettingDays - penaltyDays);
            }
            else if (input.Type == RequestType.WorkAtOffice)
            {
                var wfhMaxOfficeStr = await SettingManager.GetSettingValueAsync(AppSettingNames.WfhMaxOfficeDaysPerWeek);
                var wfhDaysInAdvanceStr = await SettingManager.GetSettingValueAsync(AppSettingNames.WfhDaysInAdvanceToRequestOffice);
                wfhMaxOffice = int.TryParse(wfhMaxOfficeStr, out var maxOff) ? maxOff : 1;
                wfhDaysInAdvance = int.TryParse(wfhDaysInAdvanceStr, out var dAdv) ? dAdv : 7;
            }
            else if (input.Absences.Any(s => s.DateType == DayType.Custom))
            {
                var wfhSettingStr = await SettingManager.GetSettingValueAsync(AppSettingNames.WFHSetting);
                MAX_ALLOW_REMOTE_DAY = int.TryParse(wfhSettingStr, out var days) ? days : 1;
            }

            var requestDateAts = input.Absences.Select(s => s.DateAt.Date);

            var dbRequests = (from r in WorkScope.GetAll<AbsenceDayRequest>()
                              join d in WorkScope.GetAll<AbsenceDayDetail>()
                                  .Where(s => s.Request.UserId == userId)
                                  .Where(s => requestDateAts.Contains(s.DateAt.Date))
                              on r.Id equals d.RequestId
                              select new RequestInfoDto
                              {
                                  Type = r.Type,
                                  AbsenceTime = d.AbsenceTime,
                                  Date = d.DateAt.Date,
                                  DateType = d.DateType,
                                  Hour = d.Hour,
                                  Id = d.Id,
                                  RequestId = r.Id,
                                  Status = r.Status
                              }).ToList();

            validateRequests(userId, input, dbRequests);

            await validateOffType(input, requester.Type);

            var setDayOffSetting = WorkScope.GetAll<DayOffSetting>()
                .Select(s => s.DayOff.Date)
                .ToHashSet();

            var lastWeekAbsenceDates = input.Type == RequestType.Remote
                ? await GetLastWeekAbsenceDatesAsync(input, userId)
                : new List<DateTime>();
            var weeklyRequestCounts = (input.Type == RequestType.Remote || input.Type == RequestType.WorkAtOffice)
                ? await GetWeeklyRequestCountsAsync(input, userId)
                : new Dictionary<DateTime, int>();

            var mapDateAtToRequestCount = new Dictionary<DateTime, int>();
            var today = DateTime.Now.Date;

            foreach (var abs in input.Absences)
            {
                if (setDayOffSetting.Contains(abs.DateAt.Date))
                {
                    throw new UserFriendlyException(string.Format("{0} is not a working day.", DateTimeUtils.ToString(abs.DateAt)));
                }
                //insert absence day request
                var absencedayRequest = new AbsenceDayRequest
                {
                    UserId = userId,
                    DayOffTypeId = input.DayOffTypeId,
                    Type = input.Type,
                    Reason = input.Reason,
                    Status = RequestStatus.Pending
                };

                //insert absence day detail
                var absenceDayDetail = new AbsenceDayDetail
                {
                    RequestId = 0,
                    DateAt = abs.DateAt,
                    DateType = abs.DateType,
                    Hour = abs.Hour,
                    AbsenceTime = abs.AbsenceTime
                };

                if (abs.DateType != DayType.Custom)
                {
                    if (abs.DateType == DayType.Fullday) absenceDayDetail.Hour = 8;
                    else if (abs.DateType == DayType.Morning)
                    {
                        absenceDayDetail.Hour = requester.MorningWorking;
                    }
                    else
                    {
                        absenceDayDetail.Hour = requester.AfternoonWorking;
                    }
                }

                //Check is Rejected
                var rejectedAbsDetail = dbRequests.Where(s => s.Date == abs.DateAt.Date)
                                                    .Where(s => s.Status == RequestStatus.Rejected)
                                                    .Select(s => new { s.RequestId, s.Id })
                                                    .FirstOrDefault();

                if (rejectedAbsDetail != null)
                {
                    await WorkScope.GetRepo<AbsenceDayRequest>().DeleteAsync(rejectedAbsDetail.RequestId);
                    await WorkScope.GetRepo<AbsenceDayDetail>().DeleteAsync(rejectedAbsDetail.Id);
                }

                if (input.Type == RequestType.Remote)
                {
                    ApplyRemotePolicy(abs, absencedayRequest, dbRequests, setDayOffSetting, lastWeekAbsenceDates, weeklyRequestCounts, MAX_ALLOW_REMOTE_DAY, penaltyDays, today);
                }
                else if (input.Type == RequestType.WorkAtOffice)
                {
                    ApplyWorkAtOfficePolicy(abs, absencedayRequest, weeklyRequestCounts, wfhMaxOffice, wfhDaysInAdvance, today);
                }

                if (abs.DateType == DayType.Custom)
                {
                    var conflictRequest = dbRequests.FirstOrDefault(s => s.Date == abs.DateAt.Date
                        && (s.Type == RequestType.Remote || s.Type == RequestType.Off)
                        && (s.Status == RequestStatus.Pending || s.Status == RequestStatus.Approved));
                    if (conflictRequest != null)
                    {
                        string requestTypeName = "";
                        if (conflictRequest.Type == RequestType.Remote)
                        {
                            requestTypeName = "Remote";
                        }
                        else
                        {
                            requestTypeName = "Off/Custom";
                        }
                        throw new UserFriendlyException($"Cannot submit Tardiness/Early request for {abs.DateAt:dd/MM/yyyy} due to existing {requestTypeName} request");
                    }

                    var firstDayOfMonth = DateTimeUtils.FirstDayOfMonth(abs.DateAt);
                    var numberCustomDayInMonth = 0;

                    var firstDayOfWeek = DateTimeUtils.FirstDayOfWeek(abs.DateAt);
                    var numberCustomDayInWeek = 0;
                    var numberRemoteDayInWeek = 0;

                    if (mapDateAtToRequestCount.ContainsKey(firstDayOfMonth) && mapDateAtToRequestCount.ContainsKey(firstDayOfWeek))
                    {
                        numberCustomDayInWeek = mapDateAtToRequestCount[firstDayOfWeek];
                        numberCustomDayInMonth = mapDateAtToRequestCount[firstDayOfMonth];
                    }
                    else
                    {
                        numberCustomDayInWeek = CountCustomDayOfUserInWeek(abs.DateAt, userId);
                        if (!mapDateAtToRequestCount.ContainsKey(firstDayOfWeek))
                            mapDateAtToRequestCount.Add(firstDayOfWeek, numberCustomDayInWeek);

                        numberCustomDayInMonth = CountCustomDayOfUserInMonth(abs.DateAt, userId);
                        if (!mapDateAtToRequestCount.ContainsKey(firstDayOfMonth))
                            mapDateAtToRequestCount.Add(firstDayOfMonth, numberCustomDayInMonth);
                    }

                    if ((numberCustomDayInWeek > int.Parse(timesCanLateAndEarlyInWeek) - 1) || (numberCustomDayInMonth > int.Parse(timesCanLateAndEarlyInMonth) - 1))
                    {
                        absencedayRequest.Status = RequestStatus.Rejected;
                    }
                    else
                    {
                        if (mapDateAtToRequestCount.ContainsKey(firstDayOfWeek))
                            mapDateAtToRequestCount[firstDayOfWeek] = numberCustomDayInWeek + 1;
                        else
                            mapDateAtToRequestCount.Add(firstDayOfWeek, 1);

                        if (mapDateAtToRequestCount.ContainsKey(firstDayOfMonth))
                            mapDateAtToRequestCount[firstDayOfMonth] = numberCustomDayInMonth + 1;
                        else
                            mapDateAtToRequestCount.Add(firstDayOfMonth, 1);
                    }

                    numberRemoteDayInWeek = CountRemoteDayOfUserInWeek(abs.DateAt, userId);

                    if (numberRemoteDayInWeek > MAX_ALLOW_REMOTE_DAY - 1)
                    {
                        absencedayRequest.Status = RequestStatus.Rejected;
                    }
                }

                if (input.Type == RequestType.Off)
                {
                    var hasPendingOrApprovedCustomOff = dbRequests.Any(s => s.Date == abs.DateAt.Date
                        && s.Type == RequestType.Off
                        && s.DateType == DayType.Custom
                        && (s.Status == RequestStatus.Pending || s.Status == RequestStatus.Approved));
                    if (hasPendingOrApprovedCustomOff)
                    {
                        throw new UserFriendlyException($"Cannot submit Off request for {abs.DateAt:dd/MM/yyyy} due to existing Tardiness/Early request");
                    }
                }

                var requestId = await WorkScope.InsertAndGetIdAsync(absencedayRequest);
                absenceDayDetail.RequestId = requestId;

                await WorkScope.InsertAsync(absenceDayDetail);
                CurrentUnitOfWork.SaveChanges();

                abs.Status = absencedayRequest.Status;
                abs.RequestId = requestId;
            }

            await notify(requester, input);
            return input;
        }

        /// <summary>
        /// Returns distinct previous-week (Mon-Fri) Off/Remote dates so ApplyRemotePolicy can check if the user worked enough office days last week.
        /// </summary>
        private async Task<List<DateTime>> GetLastWeekAbsenceDatesAsync(MyRequestDto input, long userId)
        {
            var distinctMondays = input.Absences.Select(a => DateTimeUtils.FirstDayOfWeek(a.DateAt.Date)).Distinct().ToList();
            var minPrevMonday = distinctMondays.Min().AddDays(-7);
            var maxPrevFriday = distinctMondays.Max().AddDays(-3);

            return await WorkScope.GetAll<AbsenceDayRequest>()
                .Join(WorkScope.GetAll<AbsenceDayDetail>(),
                    r => r.Id,
                    d => d.RequestId,
                    (r, d) => new { Request = r, Detail = d })
                .Where(x => x.Request.UserId == userId)
                .Where(x => x.Detail.DateAt.Date >= minPrevMonday && x.Detail.DateAt.Date <= maxPrevFriday)
                .Where(x => x.Request.Status == RequestStatus.Pending || x.Request.Status == RequestStatus.Approved)
                .Where(x => x.Request.Type == RequestType.Off || x.Request.Type == RequestType.Remote)
                .Select(x => x.Detail.DateAt.Date)
                .Distinct()
                .ToListAsync();
        }

        /// <summary>
        /// Returns a week-to-count map (keyed by Monday) of existing non-rejected requests so Remote/WorkAtOffice policies can enforce weekly quotas .
        /// </summary>
        private async Task<Dictionary<DateTime, int>> GetWeeklyRequestCountsAsync(MyRequestDto input, long userId)
        {
            var distinctMondays = input.Absences.Select(a => DateTimeUtils.FirstDayOfWeek(a.DateAt.Date)).Distinct().ToList();
            var minMonday = distinctMondays.Min();
            var maxSunday = distinctMondays.Max().AddDays(6);

            var existingDates = await WorkScope.All<AbsenceDayDetail>()
                .Where(s => s.Request.UserId == userId)
                .Where(s => s.Request.Status != RequestStatus.Rejected)
                .Where(s => s.DateAt.Date >= minMonday && s.DateAt.Date <= maxSunday)
                .Where(s => input.Type == RequestType.Remote
                    ? (s.Request.Type == RequestType.Remote || (s.Request.Type == RequestType.Off && s.DateType == DayType.Custom))
                    : s.Request.Type == RequestType.WorkAtOffice)
                .Select(s => s.DateAt.Date)
                .Distinct()
                .ToListAsync();

            return distinctMondays.ToDictionary(
                monday => monday,
                monday => existingDates.Count(d => d >= monday && d <= monday.AddDays(6)));
        }

        /// <summary>
        /// Checks Remote request conflicts and updates status/error message for a single absence date (same-week auto-reject, weekly quota, and previous-week office days) using preloaded data.
        /// </summary>
        private static void ApplyRemotePolicy(
            AbsenceDayDetailDto abs,
            AbsenceDayRequest request,
            List<RequestInfoDto> dbRequests,
            HashSet<DateTime> setDayOffSetting,
            List<DateTime> lastWeekAbsenceDates,
            Dictionary<DateTime, int> weeklyRequestCounts,
            int maxAllowRemoteDay,
            int penaltyDays,
            DateTime today)
        {
            var hasPendingOrApprovedCustomOff = dbRequests.Any(s => s.Date == abs.DateAt.Date
                && s.Type == RequestType.Off
                && s.DateType == DayType.Custom
                && (s.Status == RequestStatus.Pending || s.Status == RequestStatus.Approved));
            if (hasPendingOrApprovedCustomOff)
            {
                throw new UserFriendlyException($"Cannot submit Remote request for {abs.DateAt:dd/MM/yyyy} due to existing Tardiness/Early request");
            }

            var monday = DateTimeUtils.FirstDayOfWeek(abs.DateAt.Date);
            var currentWeekMonday = DateTimeUtils.FirstDayOfWeek(today);
            var previousMonday = monday.AddDays(-7);
            var previousFriday = monday.AddDays(-3);

            int absenceDaysLastWeek = lastWeekAbsenceDates.Count(d => d >= previousMonday && d <= previousFriday);
            int numberOfDayOffSettingsLastWeek = setDayOffSetting.Count(d => d >= previousMonday && d <= previousFriday);
            int threshold = Math.Max(0, maxAllowRemoteDay - numberOfDayOffSettingsLastWeek);
            bool rejectRemoteDueToLowWorkingDays = absenceDaysLastWeek > threshold;

            int numberRemoteDayInWeek = weeklyRequestCounts.TryGetValue(monday, out var count) ? count : 0;

            if (monday <= currentWeekMonday)
            {
                request.Status = RequestStatus.Rejected;
                abs.ErrorMessage = "WFH request for the current week is automatically rejected and requires Branch Director approval.";
            }
            else if (numberRemoteDayInWeek > maxAllowRemoteDay - 1)
            {
                request.Status = RequestStatus.Rejected;
                abs.ErrorMessage = penaltyDays > 0
                    ? $"Your maximum allowed remote days per week are reduced to {maxAllowRemoteDay} due to a penalty of {penaltyDays} day(s)"
                    : $"You have exceeded the maximum allowed remote days ({maxAllowRemoteDay} days) per week according to the policy";
            }
            else if (rejectRemoteDueToLowWorkingDays)
            {
                request.Status = RequestStatus.Rejected;
                abs.ErrorMessage = $"Cannot submit Remote request for {abs.DateAt:dd/MM/yyyy} due to insufficient office working days in the previous week";
            }
            else
            {
                weeklyRequestCounts[monday] = numberRemoteDayInWeek + 1;
            }
        }

        /// <summary>
        /// Updates status/error message for a single WorkAtOffice absence date (advance notice and weekly quota) using preloaded weekly counts.
        /// </summary>
        private static void ApplyWorkAtOfficePolicy(
            AbsenceDayDetailDto abs,
            AbsenceDayRequest request,
            Dictionary<DateTime, int> weeklyRequestCounts,
            int wfhMaxOffice,
            int wfhDaysInAdvance,
            DateTime today)
        {
            var monday = DateTimeUtils.FirstDayOfWeek(abs.DateAt.Date);
            int numberWorkAtOfficeInWeek = weeklyRequestCounts.TryGetValue(monday, out var count) ? count : 0;

            if ((abs.DateAt.Date - today).TotalDays < wfhDaysInAdvance)
            {
                request.Status = RequestStatus.Rejected;
                abs.ErrorMessage = $"Work at Office request must be submitted at least {wfhDaysInAdvance} day(s) in advance. The request has been automatically rejected and requires Branch Director approval.";
            }
            else if (numberWorkAtOfficeInWeek > wfhMaxOffice - 1)
            {
                request.Status = RequestStatus.Rejected;
                abs.ErrorMessage = $"You have exceeded the maximum allowed Work at Office days ({wfhMaxOffice} days) per week according to the policy";
            }
            else
            {
                weeklyRequestCounts[monday] = numberWorkAtOfficeInWeek + 1;
            }
        }
        private void validateRequests(long userId, MyRequestDto input, IEnumerable<RequestInfoDto> dbRequests)
        {
            // Không có request

            if (input.Absences.Count() == 0)
            {
                throw new UserFriendlyException("Requests không hợp lệ");
            }


            // Đi muộn về sớm nhưng không phải request off

            if (!input.IsValidDiMuonVeSom())
            {
                throw new UserFriendlyException($"Request đi muộn/về sớm các ngày sau không đúng định dạng: {input.GetInValidDiMuonVeSom()}");
            }

            var dbMyRequestDetail = dbRequests
                                    .Where(s => s.Status != RequestStatus.Rejected);

            if (input.Type == RequestType.Remote || input.Type == RequestType.WorkAtOffice)
            {
                string reqTypeName = input.Type == RequestType.Remote ? "Remote" : "Work at Office";
                foreach (var abs in input.Absences)
                {
                    if (abs.DateType == DayType.Morning)
                    {
                        bool hasOffAfternoon = dbMyRequestDetail.Any(d => d.Date == abs.DateAt.Date && d.Type == RequestType.Off && d.DateType == DayType.Afternoon);
                        if (!hasOffAfternoon)
                        {
                            throw new UserFriendlyException($"{reqTypeName} request in the morning is only allowed if you have an Off request in the afternoon on {abs.DateAt:dd/MM/yyyy}.");
                        }
                    }
                    else if (abs.DateType == DayType.Afternoon)
                    {
                        bool hasOffMorning = dbMyRequestDetail.Any(d => d.Date == abs.DateAt.Date && d.Type == RequestType.Off && d.DateType == DayType.Morning);
                        if (!hasOffMorning)
                        {
                            throw new UserFriendlyException($"{reqTypeName} request in the afternoon is only allowed if you have an Off request in the morning on {abs.DateAt:dd/MM/yyyy}.");
                        }
                    }
                    else if (abs.DateType != DayType.Fullday)
                    {
                        throw new UserFriendlyException($"{reqTypeName} request on {abs.DateAt:dd/MM/yyyy} is only allowed for Full day, or combined with an Off request.");
                    }
                }
            }

            // Thời gian đi muộn + về sớm vượt quá

            var MaxDiMuonVeSomHour = double.Parse(SettingManager.GetSettingValueForApplicationAsync(AppSettingNames.TotalTimeAbsenceTime).Result);

            var dicDiMuonVeSomDB = dbMyRequestDetail.Where(s => s.Type == RequestType.Off)
                .Where(s => s.DateType == DayType.Custom)
                .GroupBy(s => s.Date)
                .ToDictionary(s => s.Key, s => s.Sum(x => x.Hour));

            var arrDiMuonVeSomOver = input.Absences.Where(s => s.DateType == DayType.Custom)
                .Select(s => new
                {
                    s.DateAt.Date,
                    Hour = s.Hour + (dicDiMuonVeSomDB.ContainsKey(s.DateAt.Date) ? dicDiMuonVeSomDB[s.DateAt.Date] : 0)
                }).Where(s => s.Hour > MaxDiMuonVeSomHour)
            .Select(s => s.Date.ToString("dd-MM-yyyy")).ToArray();

            if (arrDiMuonVeSomOver.Count() > 0)
            {
                throw new UserFriendlyException(string.Format($"Tổng thời gian đi muộn/về sớm vượt quá số giờ quy định ({MaxDiMuonVeSomHour}h): " +
                    $"{string.Join(", ", arrDiMuonVeSomOver)}"));
            }


            // validate 
            var inputRequests = input.Absences.Select(s => new
            {
                s.DateAt,
                Request = new MyRequest
                {
                    Type = input.Type,
                    DateType = s.DateType,
                    AbsenceTime = s.AbsenceTime
                }
            }).AsEnumerable();


            var dbMyRequestDays = dbMyRequestDetail
                                    .GroupBy(s => s.Date)
                                    .ToDictionary(s => s.Key,
                                                  s => s.Select(x => new MyRequest
                                                  {
                                                      Type = x.Type,
                                                      AbsenceTime = x.AbsenceTime,
                                                      DateType = x.DateType
                                                  })
                                    );

            foreach (var dayRequest in inputRequests)
            {
                //if(dayRequest.Request == null)
                //    throw new UserFriendlyException(string.Format("Request null at " + dayRequest.DateAt));

                if (dbMyRequestDays.ContainsKey(dayRequest.DateAt) && !RequestUtils.checkValidate(dbMyRequestDays[dayRequest.DateAt], dayRequest.Request))
                    throw new UserFriendlyException($"Request invalid on {dayRequest.DateAt.Date.ToString("dd-MM-yyyy")}");
            }

        }

        private async System.Threading.Tasks.Task validateOffType(MyRequestDto input, Usertype? userType)
        {
            if (input.Type == RequestType.Off)
            {
                //check length Absenceday
                double countDay = 0;
                foreach (var abs in input.Absences)
                {
                    if (abs.DateType == DayType.Fullday) countDay++;
                    else countDay += 0.5;
                }
                var dayOffType = await WorkScope.GetAll<DayOffType>()
                    .Where(s => s.Id == input.DayOffTypeId)
                    .Select(s => new { s.Status, s.Length }).FirstOrDefaultAsync();

                if (dayOffType.Status == OffTypeStatus.CoPhep && (!userType.HasValue || userType != Usertype.Staff))
                {//ko mat ngay phep
                    throw new UserFriendlyException(string.Format("Your Type is not STAFF. The Off type is allow for STAFF Only!"));
                }

                if (countDay > dayOffType.Length && dayOffType.Status == OffTypeStatus.CoPhep)
                    throw new UserFriendlyException(string.Format("Bạn KHÔNG thể nghỉ quá số ngày phép cho phép!"));

            }
        }

        private async System.Threading.Tasks.Task processTimekeepingForRequestOff(User requestUser, AbsenceDayDetailDto abs)
        {
            if (abs.DateAt > DateTimeUtils.GetNow().Date)
            {
                return;
            }
            var userId = requestUser.Id;
            var userInfo = ObjectMapper.Map<UserDto>(requestUser);

            var timeKeeping = await WorkScope.GetAll<Timekeeping>()
           .Where(s => s.DateAt.Date == abs.DateAt.Date && s.UserId == userId)
           .FirstOrDefaultAsync();

            if (timeKeeping != default && userInfo != default)
            {
                Dictionary<long, MapAbsenceUserDto> mapAbsenceUsers = new Dictionary<long, MapAbsenceUserDto>();
                mapAbsenceUsers.Add(userId, new MapAbsenceUserDto { UserId = userId, DateType = abs.DateType, AbsenceTime = abs.AbsenceTime, Hour = abs.Hour });
                TimesheetUserDto user = new TimesheetUserDto
                {
                    UserId = userId,
                    AfternoonEndAt = requestUser.AfternoonEndAt,
                    AfternoonStartAt = requestUser.AfternoonStartAt,
                    MorningWorking = requestUser.MorningWorking,
                    AfternoonWorking = requestUser.AfternoonWorking,
                    MorningEndAt = requestUser.MorningEndAt,
                    MorningStartAt = requestUser.MorningStartAt
                };

                var t = _timeKeepingService.CaculateCheckInOutTime(mapAbsenceUsers, user);

                timeKeeping.RegisterCheckIn = t.CheckIn;
                timeKeeping.RegisterCheckOut = t.CheckOut;
                _timeKeepingService.CheckIsPunished(timeKeeping);

                await WorkScope.GetRepo<Timekeeping>().UpdateAsync(timeKeeping);
            }

        }
        private int CountRemoteDayOfUserInWeek(DateTime day, long userId)
        {
            DateTime startDayOfWeek = DateTimeUtils.FirstDayOfWeek(day);
            DateTime endDayOfWeek = DateTimeUtils.LastDayOfWeek(day);

            return WorkScope.All<AbsenceDayDetail>()
                .Include(s => s.Request)
                .Where(s => s.Request.UserId == userId)
                .Where(s => s.Request.Type == RequestType.Remote || (s.Request.Type == RequestType.Off && s.DateType == DayType.Custom))
                .Where(s => s.Request.Status != RequestStatus.Rejected)
                .Where(s => s.DateAt >= startDayOfWeek && s.DateAt.Date <= endDayOfWeek)
                .Select(s => s.DateAt.Date)
                .Distinct()
                .Count();
        }

        private int CountCustomDayOfUserInMonth(DateTime day, long userId)
        {
            DateTime startDayOfMonth = DateTimeUtils.FirstDayOfMonth(day);
            DateTime endDayOfMonth = DateTimeUtils.LastDayOfMonth(day);

            return WorkScope.All<AbsenceDayDetail>()
                .Include(s => s.Request)
                .Where(s => s.Request.UserId == userId)
                .Where(s => s.DateType == DayType.Custom)
                .Where(s => s.Request.Status != RequestStatus.Rejected)
                .Where(s => s.DateAt >= startDayOfMonth && s.DateAt.Date <= endDayOfMonth)
                .Select(s => s.DateAt.Date)
                .Distinct()
                .Count();
        }

        private int CountCustomDayOfUserInWeek(DateTime day, long userId)
        {
            DateTime startDayOfWeek = DateTimeUtils.FirstDayOfWeek(day);
            DateTime endDayOfWeek = DateTimeUtils.LastDayOfWeek(day);

            return WorkScope.All<AbsenceDayDetail>()
                .Include(s => s.Request)
                .Where(s => s.Request.UserId == userId)
                .Where(s => s.DateType == DayType.Custom)
                .Where(s => s.Request.Status != RequestStatus.Rejected)
                .Where(s => s.DateAt >= startDayOfWeek && s.DateAt.Date <= endDayOfWeek)
                .Select(s => s.DateAt.Date)
                .Distinct()
                .Count();
        }

        private async System.Threading.Tasks.Task notify(NotifyUserInfoDto requester, MyRequestDto input)
        {
            var receivers = await getReceiverSendRequestList(requester.UserId);
            var offTypeName = "";
            if (input.Type == RequestType.Off)
            {
                offTypeName = await WorkScope.GetAll<DayOffType>()
                    .Where(s => s.Id == input.DayOffTypeId)
                    .Select(s => s.Name)
                    .FirstOrDefaultAsync();
            }

            await notifyEmailWhenSubmitRequest(requester, input, receivers, offTypeName);
            await notifyKomuWhenSubmitRequest(requester, input, receivers, offTypeName);
        }

        private async System.Threading.Tasks.Task notifyKomuWhenSubmitRequest(NotifyUserInfoDto requester, MyRequestDto input, List<ProjectPMDto> receivers, string offTypeName)
        {
            var enableNotify = await SettingManager.GetSettingValueForApplicationAsync(AppSettingNames.SendKomuRequest);
            if (enableNotify != "true")
            {
                Logger.Info("notifyKomuWhenSubmitRequest() SendKomuRequest=" + enableNotify + ", AbpSessionUserId=" + AbpSession.UserId);
                return;
            }
            var alreadySentToPMIds = new HashSet<long>();
            foreach (var project in receivers)
            {
                if (!project.IsNoticeKMRequestOffDate)
                {
                    Logger.Info($"notifyKomuWhenSubmitRequest() projectId={project.ProjectId}, IsNotifyKomu={project.IsNoticeKMRequestOffDate}, KomuChannelId={project.KomuChannelId}");
                }
                else
                {
                    var Message = $"PM {project.KomuPMsTag(alreadySentToPMIds)}: {requester.KomuAccountInfo(project.notifyChannel)} " +
                        $"has sent a request**{input.GetRequestName(offTypeName)}**" +
                        $"for following dates:\n ```{input.ToKomuStringRequestDates()}```" +
                        $"Reason: ```{input.Reason}```";

                    switch (project.notifyChannel)
                    {
                        case NotifyChannel.KOMU:
                            _komuService.NotifyToChannel(Message, project.KomuChannelId);
                            break;
                        case NotifyChannel.Mezon:
                            _mezonService.NotifyToChannel(project.mezonUrl, Message);
                            break;
                    }
                    processAlreadySentToPMs(alreadySentToPMIds, project.PMs);
                }
            }
        }

        private string GenerateSubmitRequestEmailTemplateHtml(
            string requesterFullName,
            string reason,
            string offTypeName,
            string timeHtml)
        {
            return $@"
                    <!DOCTYPE html>
                    <html lang='vi'>
                    <head>
                        <meta charset='UTF-8' />
                        <meta name='viewport' content='width=device-width, initial-scale=1.0' />
                    </head>
                    <body style='margin:0; padding:0; background-color:#f4f6f8; font-family:Arial, Helvetica, sans-serif; color:#1f2937;'>
                        <table role='presentation' cellpadding='0' cellspacing='0' border='0' width='100%' style='background-color:#f4f6f8; margin:0; padding:24px 0;'>
                            <tr>
                                <td align='center'>
                                    <table role='presentation' cellpadding='0' cellspacing='0' border='0' width='850' style='width:850px; max-width:850px; background-color:#ffffff; border-radius:12px; overflow:hidden; border:1px solid #e5e7eb;'>
                                        <tr>
                                            <td style='background-color:#111827; padding:24px 32px;'>
                                                <div style='font-size:22px; line-height:30px; font-weight:bold; color:#ffffff;'>
                                                    Off request is waiting to be approved or rejected
                                                </div>
                                            </td>
                                        </tr>
                                        <tr>
                                            <td style='padding:8px 32px 32px 32px;'>
                                                <div style='background:#f9fafb; border:1px solid #e5e7eb; border-radius:10px; margin-top:20px; padding:20px;'>
                                                    <div style='margin:0; color:#111827; font-size:14px; line-height:22px;'>
                                                        <p style='margin-top:0;'><strong>Name:</strong> {requesterFullName}</p>
                                                        <p><strong>Reason:</strong> {reason}</p>
                                                        <p><strong>Off type:</strong> {offTypeName}</p>
                                                        <p style='margin: 0 0 8px 0;'><strong>Requested Date(s):</strong></p>
                                                        <div style='background:#ffffff; border:1px solid #d1d5db; border-radius:6px; padding:12px 16px;'>
                                                            <ul style='margin:0; padding-left:20px; color:#374151; font-size:14px;'>
                                                                {timeHtml}
                                                            </ul>
                                                        </div>
                                                    </div>
                                                </div>
                                            </td>
                                        </tr>
                                    </table>
                                </td>
                            </tr>
                        </table>
                    </body>
                    </html>";
        }

        private async System.Threading.Tasks.Task notifyEmailWhenSubmitRequest(NotifyUserInfoDto requester, MyRequestDto input, List<ProjectPMDto> receivers, string offTypeName)
        {
            var enableNotify = await SettingManager.GetSettingValueForApplicationAsync(AppSettingNames.SendEmailRequest);
            if (enableNotify != "true")
            {
                Logger.Info("notifyEmailWhenSubmitRequest() SendEmailRequest=" + enableNotify + ", AbpSessionUserId=" + AbpSession.UserId);
                return;
            }

            var emailSubject = $"{requester.ToEmailString()} sent off request";

            var timeHtml = string.Join("", input.ToEmailString()
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(time => $"<li style='margin-bottom: 4px;'>{time.Trim()}</li>"));

            var emailBody = GenerateSubmitRequestEmailTemplateHtml(
                requesterFullName: requester.FullName,
                reason: input.Reason,
                offTypeName: offTypeName,
                timeHtml: timeHtml
            );

            var targetEmails = getPMEmails(receivers);
            var hrEmails = await getHREmails();

            targetEmails.AddRange(hrEmails);
            targetEmails = targetEmails.Distinct().ToList();

            await _backgroundJobManager.EnqueueAsync<EmailBackgroundJob, EmailBackgroundJobArgs>(new EmailBackgroundJobArgs
            {
                TargetEmails = targetEmails,
                Body = emailBody,
                Subject = emailSubject
            }, BackgroundJobPriority.High, new TimeSpan(TimeSpan.TicksPerMinute));
        }

        private List<string> getPMEmails(List<ProjectPMDto> PMs)
        {
            var result = new List<string>();
            foreach (var pm in PMs)
            {
                if (pm.IsNotifyEmail)
                {
                    result.AddRange(pm.PMs.Select(s => s.EmailAddress).ToList());
                }
            }
            return result;
        }

        private async Task<List<string>> getHREmails()
        {
            var result = new List<string>();

            var emailHR = await SettingManager.GetSettingValueAsync(AppSettingNames.EmailHR);
            result.Add(Convert.ToString(emailHR));

            return result;
        }

        public async Task<List<ProjectPMDto>> getReceiverSendRequestList(long requesterId)
        {
            var queryPMs = WorkScope.GetAll<ProjectUser>().Include(s => s.User)
            .Where(s => s.Project.Status == ProjectStatus.Active)
            .Where(s => s.Type == ProjectUserType.PM)
            .GroupBy(s => s.ProjectId)
            .ToDictionary(g => g.Key, g => g.Select(s => new NotifyUserInfoDto
            {
                EmailAddress = s.User.EmailAddress,
                FullName = s.User.FullName,
                KomuUserId = s.User.KomuUserId,
                UserId = s.UserId
            }).ToList());

            var result = await WorkScope.GetAll<ProjectUser>()
            .Where(s => s.UserId == requesterId)
            .Where(s => s.Project.Status == ProjectStatus.Active)
            .Where(s => s.Type != ProjectUserType.DeActive)
            .Select(s => new ProjectPMDto
            {
                ProjectId = s.ProjectId,
                notifyChannel = s.Project.notifyChannel,
                mezonUrl = s.Project.mezonUrl,
                KomuChannelId = s.Project.KomuChannelId,
                IsNoticeKMRequestOffDate = s.Project.IsNoticeKMRequestOffDate,
                IsNotifyEmail = false,
                PMs = queryPMs.ContainsKey(s.ProjectId) ? queryPMs[s.ProjectId] : new List<NotifyUserInfoDto>(),
            }).ToListAsync();
            return result;
        }

        public async Task<List<ProjectPMDto>> getReceiverApproveRejectList(long requesterId)
        {
            var queryPMs = WorkScope.GetAll<ProjectUser>().Include(s => s.User)
            .Where(s => s.Project.Status == ProjectStatus.Active)
            .Where(s => s.Type == ProjectUserType.PM)
            .GroupBy(s => s.ProjectId)
            .ToDictionary(g => g.Key, g => g.Select(s => new NotifyUserInfoDto
            {
                EmailAddress = s.User.EmailAddress,
                FullName = s.User.FullName,
                KomuUserId = s.User.KomuUserId,
                UserId = s.UserId
            }).ToList());

            var result = await WorkScope.GetAll<ProjectUser>()
            .Where(s => s.UserId == requesterId)
            .Where(s => s.Project.Status == ProjectStatus.Active)
            .Where(s => s.Type != ProjectUserType.DeActive)
            .Select(s => new ProjectPMDto
            {
                ProjectId = s.ProjectId,
                notifyChannel = s.Project.notifyChannel,
                mezonUrl = s.Project.mezonUrl,
                KomuChannelId = s.Project.KomuChannelId,
                IsNoticeKMApproveRequestOffDate = s.Project.IsNoticeKMApproveRequestOffDate,
                IsNotifyEmail = false,
                PMs = queryPMs.ContainsKey(s.ProjectId) ? queryPMs[s.ProjectId] : new List<NotifyUserInfoDto>(),
            }).ToListAsync();
            return result;
        }

        [AbpAuthorize(Ncc.Authorization.PermissionNames.MyAbsenceDay_View)]
        public async Task<List<GetMyRequestDto>> GetAllMyRequest(DateTime? startDate, DateTime? endDate, RequestType? type, DayType? dayType)
        {
            var query = from u in WorkScope.GetAll<AbsenceDayRequest>()
                        join t in WorkScope.GetAll<AbsenceDayDetail>()
                        .Where(s => !startDate.HasValue || s.DateAt >= startDate)
                        .Where(s => !endDate.HasValue || s.DateAt <= endDate)
                        .Where(s => !type.HasValue || type.Value < 0 || s.Request.Type == type.Value)
                        .WhereIf(dayType.HasValue && dayType.Value > 0, s => s.DateType == dayType.Value)
                        .Where(s => s.Request.UserId == AbpSession.UserId.Value)
                        on u.Id equals t.RequestId
                        select new GetMyRequestDto
                        {
                            Id = u.Id,
                            DayOffName = u.DayOffType.Name,
                            FullName = u.User.FullName,
                            UserId = u.UserId,
                            Reason = u.Reason,
                            Status = u.Status,
                            Type = u.Type,
                            Detail = new RequestDetailDto
                            {
                                Id = t.Id,
                                DateAt = t.DateAt.ToString("yyyy-MM-dd"),
                                DateType = t.DateType,
                                Hour = t.Hour,
                                AbsenceTime = t.AbsenceTime,
                            }
                        };
            return await query.ToListAsync();
        }
        [AbpAuthorize(Ncc.Authorization.PermissionNames.MyAbsenceDay_View)]
        public List<GetListMyRequestByDayDto> GetAllMyRequestNew(DateTime? startDate, DateTime? endDate, RequestType? type)
        {
            var query = from u in WorkScope.GetAll<AbsenceDayRequest>()
                            .Where(s => !type.HasValue || s.Type == type)
                        join t in WorkScope.GetAll<AbsenceDayDetail>()
                            .Where(s => !startDate.HasValue || s.DateAt >= startDate)
                            .Where(s => !endDate.HasValue || s.DateAt <= endDate)
                            .Where(s => s.Request.UserId == AbpSession.UserId.Value)
                        on u.Id equals t.RequestId
                        select new
                        {
                            DateAt = t.DateAt,
                            Requests = new GetMyRequestDto
                            {
                                Id = u.Id,
                                DayOffName = u.DayOffType.Name,
                                FullName = u.User.FullName,
                                UserId = u.UserId,
                                Reason = u.Reason,
                                Status = u.Status,
                                Type = u.Type,
                                Detail = new RequestDetailDto
                                {
                                    Id = t.Id,
                                    DateAt = t.DateAt.ToString("yyyy-MM-dd"),
                                    DateType = t.DateType,
                                    Hour = t.Hour,
                                    AbsenceTime = t.AbsenceTime,
                                }
                            }
                        };

            var result = query.GroupBy(s => s.DateAt)
                              .Select(s => new GetListMyRequestByDayDto
                              {
                                  DateAt = s.Key,
                                  Requests = s.Select(x => x.Requests).ToList()
                              });

            return result.ToList();
        }
        [AbpAuthorize(Ncc.Authorization.PermissionNames.MyAbsenceDay_CancelRequest)]
        public async System.Threading.Tasks.Task CancelMyRequest(long requestId)
        {

            var requestDetail = await WorkScope.GetAll<AbsenceDayDetail>().Include(s => s.Request)
                                                     .Where(x => x.RequestId == requestId)
                                                     .FirstOrDefaultAsync();

            if (requestDetail?.DateAt.Date < DateTimeUtils.GetNow())
            {
                throw new UserFriendlyException("You can't cancel request in the PAST! Contact your PM to reject it");
            }

            if (requestDetail.Request.UserId != AbpSession.UserId.Value)
            {
                throw new UserFriendlyException("The request is not your");
            }

            requestDetail.Request.Status = RequestStatus.Rejected;
            await WorkScope.UpdateAsync(requestDetail.Request);

            await notifyKomuWhenCancelMyRequest(requestDetail);
        }

        private async System.Threading.Tasks.Task notifyKomuWhenCancelMyRequest(AbsenceDayDetail requestDetail)
        {
            var enableNotify = await SettingManager.GetSettingValueForApplicationAsync(AppSettingNames.SendKomuRequest);
            if (enableNotify != "true")
            {
                Logger.Info("notifyKomuWhenApproveOrRejectRequest() SendKomuRequest=" + enableNotify + ", AbpSessionUserId=" + AbpSession.UserId);
                return;
            }
            var receivers = await getReceiverSendRequestList(requestDetail.Request.UserId);
            var offTypeName = "";
            if (requestDetail.Request.Type == RequestType.Off)
            {
                offTypeName = await WorkScope.GetAll<DayOffType>()
                    .Where(s => s.Id == requestDetail.Request.DayOffTypeId)
                    .Select(s => s.Name)
                    .FirstOrDefaultAsync();
            }
            var requester = await getNotifyUserInfoDto(AbpSession.UserId.Value);

            var alreadySentToPMIds = new HashSet<long>();

            foreach (var project in receivers)
            {
                if (!project.IsNoticeKMRequestOffDate)
                {
                    Logger.Info($"notifyKomuWhenCancelMyRequest(): {project.ProjectId}: IsNotifyKomu={project.IsNoticeKMRequestOffDate}, KomuChannelId={project.KomuChannelId}");
                }
                else
                {
                    var pmsTag = project.KomuPMsTag(alreadySentToPMIds);
                    pmsTag = string.IsNullOrEmpty(pmsTag) ? "" : $"PM {pmsTag}: ";

                    var Message = $"{pmsTag}{requester.KomuAccountInfo(project.notifyChannel)} " +
                        $"has **cancelled** the request: **{CommonUtils.RequestTypeToString(requestDetail.Request.Type, offTypeName)}** " +
                        $"on {DateTimeUtils.ToString(requestDetail.DateAt)}";

                    switch (project.notifyChannel)
                    {
                        case NotifyChannel.KOMU:
                            _komuService.NotifyToChannel(Message, project.KomuChannelId);
                            break;
                        case NotifyChannel.Mezon:
                            _mezonService.NotifyToChannel(project.mezonUrl, Message);
                            break;
                    }
                }
                processAlreadySentToPMs(alreadySentToPMIds, project.PMs);
            }
        }

        public async Task<bool> CheckSessionUserIsPMOfUser(long userId)
        {
            var qprojectIdsOfSessionUser = WorkScope.GetAll<ProjectUser>()
                .Where(s => s.UserId == AbpSession.UserId.Value && s.Type == ProjectUserType.PM)
                .Where(s => s.Project.Status == ProjectStatus.Active)
                .Select(s => s.ProjectId);

            var qprojectIdsOfUser = WorkScope.GetAll<ProjectUser>()
                .Where(s => s.UserId == userId && s.Type != ProjectUserType.DeActive)
                .Where(s => s.Project.Status == ProjectStatus.Active)
                .Select(s => s.ProjectId);

            return await (from p in qprojectIdsOfSessionUser
                          join p2 in qprojectIdsOfUser on p equals p2
                          select p).AnyAsync();

        }

        private Timesheet.Services.W2.Dto.W2RequestMetaDto ParseW2RequestMeta(string meta)
        {
            if (string.IsNullOrWhiteSpace(meta))
            {
                return null;
            }
            try
            {
                return Newtonsoft.Json.JsonConvert.DeserializeObject<Timesheet.Services.W2.Dto.W2RequestMetaDto>(meta);
            }
            catch (Exception ex)
            {
                Logger.Warn($"ParseW2RequestMeta failed: {ex.Message}. Meta: {meta}");
                return null;
            }
        }

        [HttpPost]
        public async System.Threading.Tasks.Task ApproveRequest(long[] requestIds)
        {
            var currentUser = await WorkScope.GetAsync<User>(AbpSession.UserId.Value);
            var isViewBranch = await IsGrantedAsync(Ncc.Authorization.PermissionNames.AbsenceDayByProject_ViewByBranch);

            var isPM = await WorkScope.GetAll<ProjectUser>()
                    .Where(s => s.UserId == currentUser.Id && s.Type == ProjectUserType.PM)
                    .Where(s => s.Project.Status == ProjectStatus.Active)
                    .FirstOrDefaultAsync();

            foreach (var requestId in requestIds)
            {
                var request = await WorkScope
                .GetAll<AbsenceDayRequest>()
                .Include(ar => ar.User) // Eager loading User
                .Include(ar => ar.DayOffType)
                .FirstOrDefaultAsync(ar => ar.Id == requestId);

                if (request.Type == RequestType.Remote || request.Type == RequestType.WorkAtOffice)
                {
                    if (!isViewBranch)
                    {
                        throw new UserFriendlyException("Only the Branch Director can approve Remote or Work at Office requests!");
                    }

                    if (request.User.BranchId != currentUser.BranchId)
                    {
                        throw new UserFriendlyException("Only the Branch Director of this branch can approve Remote or Work at Office requests!");
                    }
                }

                if (isPM != null && request.UserId == currentUser.Id && !isViewBranch)
                {
                    throw new UserFriendlyException("You cannot approve your own request!");
                }

                var isPMPermission = await CheckSessionUserIsPMOfUser(request.UserId);
                if (!isViewBranch && !isPMPermission)
                {
					throw new UserFriendlyException("You are not PM of UserId " + request.UserId);
				}
                else
                {
                    var requestDetails = await WorkScope.GetAll<AbsenceDayDetail>()
                        .Where(s => s.RequestId == requestId)
                        .Select(s => new { s.DateAt, s.DateType })
                        .ToListAsync();

                    if (request.Type == RequestType.Off)
                    {
                        await _commonServices.checkIsMonthLocked(requestDetails.Select(s => s.DateAt));
                    }

                    if (requestDetails.Any())
                    {
                        bool isSpecialOff = request.DayOffType.Status == OffTypeStatus.CoPhep;
                        if (request.Type == RequestType.Off && isSpecialOff)
                        {
                            var firstDateAt = requestDetails.Min(s => s.DateAt).Date;
                            var firstDate = firstDateAt.ToString("yyyy-MM-dd");
                            var w2Requests = _w2Service.GetRequestStatus(request.User.EmailAddress, firstDate, request.User.MezonUserId);

                            if (w2Requests == null || !w2Requests.Any())
                            {
                                throw new UserFriendlyException("This Off request needs to be approved by HR on the W2 system first!");
                            }

                            var approvedW2Metas = w2Requests
                                .Where(s => s.Status == (int)RequestOffW2RequestStatus.Approved && s.Date.Date == firstDateAt)
                                .Select(s => ParseW2RequestMeta(s.Meta))
                                .Where(s => s != null)
                                .ToList();

                            // W2 Reason is the Timesheet DayOffTypeId
                            var isMatched = approvedW2Metas.Any(s =>
                                long.TryParse(s.Reason?.Trim(), out var reasonId) && reasonId == request.DayOffTypeId);

                            if (!isMatched)
                            {
                                if (approvedW2Metas.Any())
                                {
                                    var w2Reasons = string.Join(", ", approvedW2Metas.Select(s => $"{s.Reason_label} (id: {s.Reason})"));
                                    Logger.Warn($"ApproveRequest {requestId}: W2 reason [{w2Reasons}] does not match Timesheet DayOffType [{request.DayOffType.Name} (id: {request.DayOffTypeId})]");
                                    throw new UserFriendlyException($"The leave type approved on W2 ({w2Reasons}) does not match the leave type on Timesheet ({request.DayOffType.Name})!");
                                }
                                throw new UserFriendlyException("This Off request needs to be approved by HR on the W2 system first!");
                            }
                        }
                    }

                    request.Status = RequestStatus.Approved;
                    await WorkScope.UpdateAsync<AbsenceDayRequest>(request);

                    var approverId = AbpSession.UserId.Value;
                    await notifyKomuWhenApproveOrRejectRequest(request, true, approverId);
                    await sendDirectMessageWhenApproveOrRejectRequest(request, true, approverId);
                }
            }
        }

        [HttpPost]
        public async System.Threading.Tasks.Task RejectRequest(long[] requestIds)
        {
            var isViewBranch = await IsGrantedAsync(Ncc.Authorization.PermissionNames.AbsenceDayByProject_ViewByBranch);
            var currentUser = await WorkScope.GetAsync<User>(AbpSession.UserId.Value);
            foreach (var requestId in requestIds)
            {
                var request = await WorkScope.GetAll<AbsenceDayRequest>()
                    .Include(ar => ar.User)
                    .FirstOrDefaultAsync(ar => ar.Id == requestId);

                if (request == null)
                {
                    continue;
                }

                if (request.Type == RequestType.Remote || request.Type == RequestType.WorkAtOffice)
                {
                    if (!isViewBranch)
                    {
                        throw new UserFriendlyException("Only the Branch Director can reject Remote or Work at Office requests!");
                    }

                    if (request.User.BranchId != currentUser.BranchId)
                    {
                        throw new UserFriendlyException("Only the Branch Director of this branch can reject Remote or Work at Office requests!");
                    }
                }

                if (isViewBranch == true || (await CheckSessionUserIsPMOfUser(request.UserId)))
                {
                    var requestDetails = await WorkScope.GetAll<AbsenceDayDetail>()
                          .Where(s => s.RequestId == requestId)
                          .Select(s => new { s.DateAt })
                          .ToListAsync();

                    if (request.Type == RequestType.Off)
                    {
                        await _commonServices.checkIsMonthLocked(requestDetails.Select(s => s.DateAt));
                    }
                    request.Status = RequestStatus.Rejected;
                    await WorkScope.UpdateAsync<AbsenceDayRequest>(request);

                    var approverId = AbpSession.UserId.Value;
                    await notifyKomuWhenApproveOrRejectRequest(request, false, approverId);
                    await sendDirectMessageWhenApproveOrRejectRequest(request, false, approverId);
                }
                else if (!(await CheckSessionUserIsPMOfUser(request.UserId)))
                {
                    throw new UserFriendlyException("You are not PM of UserId " + request.UserId);
                }
            }
        }

        public async System.Threading.Tasks.Task notifyKomuWhenApproveOrRejectRequest(AbsenceDayRequest request, bool isApprove, long approverId)
        {
            var enableNotify = await SettingManager.GetSettingValueForApplicationAsync(AppSettingNames.SendKomuRequest);
            if (enableNotify != "true")
            {
                Logger.Info("notifyKomuWhenApproveOrRejectRequest() SendKomuRequest=" + enableNotify + ", AbpSessionUserId=" + approverId);
                return;
            }
            var offTypeName = "";
            if (request.Type == RequestType.Off)
            {
                offTypeName = await WorkScope.GetAll<DayOffType>()
                    .Where(s => s.Id == request.DayOffTypeId)
                    .Select(s => s.Name)
                    .FirstOrDefaultAsync();
            }

            var approver = await getNotifyUserInfoDto(approverId);
            var receivers = await getReceiverApproveRejectList(request.UserId);
            var requester = await getNotifyUserInfoDto(request.UserId);

            var requestDetail = await WorkScope.GetAll<AbsenceDayDetail>()
                .Where(s => s.RequestId == request.Id)
                .Select(s => new AbsenceDayDetailDto
                {
                    Id = s.Id,
                    RequestId = s.RequestId,
                    AbsenceTime = s.AbsenceTime,
                    DateAt = s.DateAt,
                    DateType = s.DateType,
                    Hour = s.Hour
                }).FirstOrDefaultAsync();

            var alreadySentToPMIds = new HashSet<long>();
            foreach (var project in receivers)
            {
                if (!project.IsNoticeKMApproveRequestOffDate)
                {
                    Logger.Info($"notifyKomuWhenApproveRequest() projectId={project.ProjectId}: IsNotifyKomu={project.IsNoticeKMApproveRequestOffDate}, KomuChannelId={project.KomuChannelId}");
                }
                else
                {
                    var pmsTag = project.KomuPMsTag(alreadySentToPMIds);
                    pmsTag = string.IsNullOrEmpty(pmsTag) ? "" : $"PM {pmsTag}:";

                    var Message = $"{pmsTag}**{approver.FullName}**" +
                        $"has**{(isApprove ? "approved" : "rejected")}**the request: {requester.KomuAccountInfo(project.notifyChannel)}" +
                        $"**{GetRequestName(request, requestDetail, offTypeName)}**{requestDetail.ToKomuString()}";

                    switch (project.notifyChannel)
                    {
                        case NotifyChannel.KOMU:
                            _komuService.NotifyToChannel(Message, project.KomuChannelId);
                            break;
                        case NotifyChannel.Mezon:
                            _mezonService.NotifyToChannel(project.mezonUrl, Message);
                            break;
                    }
                    processAlreadySentToPMs(alreadySentToPMIds, project.PMs);
                }

            }
        }

        public async System.Threading.Tasks.Task sendDirectMessageWhenApproveOrRejectRequest(AbsenceDayRequest request, bool isApprove, long approverId)
        {
            var enableNotify = await SettingManager.GetSettingValueForApplicationAsync(AppSettingNames.SendKomuRequest);
            if (enableNotify != "true")
            {
                Logger.Info("sendDirectMessageWhenApproveOrRejectRequest() SendKomuRequest=" + enableNotify + ", AbpSessionUserId=" + approverId);
                return;
            }
            var offTypeName = "";
            if (request.Type == RequestType.Off)
            {
                offTypeName = await WorkScope.GetAll<DayOffType>()
                    .Where(s => s.Id == request.DayOffTypeId)
                    .Select(s => s.Name)
                    .FirstOrDefaultAsync();
            }

            var approver = await getNotifyUserInfoDto(approverId);
            var requester = await getNotifyUserInfoDto(request.UserId);

            var requestDetail = await WorkScope.GetAll<AbsenceDayDetail>()
                .Where(s => s.RequestId == request.Id)
                .Select(s => new AbsenceDayDetailDto
                {
                    Id = s.Id,
                    RequestId = s.RequestId,
                    AbsenceTime = s.AbsenceTime,
                    DateAt = s.DateAt,
                    DateType = s.DateType,
                    Hour = s.Hour
                }).FirstOrDefaultAsync();

            var userMessage = new StringBuilder();
            userMessage.AppendLine($"PM **{approver.FullName}**" + $" has **{(isApprove ? "approved" : "rejected")}** your request:");
            userMessage.AppendLine("```");
            userMessage.AppendLine($"{GetRequestName(request, requestDetail, offTypeName)} - " + $"{requestDetail.ToKomuString()}");
            userMessage.AppendLine($"Reason: {request.Reason}");
            userMessage.AppendLine("```");
            _komuService.SendSimpleNotificationToUser(userMessage.ToString(), requester.UserName);
        }

        private string GetRequestName(AbsenceDayRequest request, AbsenceDayDetailDto absenceDayDetail, string offTypeName)
        {
            if (request.Type == RequestType.Off && absenceDayDetail.DateType == DayType.Custom)
            {
                return "Đi muộn/Về sớm";
            }
            return CommonUtils.RequestTypeToString(request.Type, offTypeName);
        }

        private void processAlreadySentToPMs(HashSet<long> alreadySentToPMIds, List<NotifyUserInfoDto> PMs)
        {
            foreach (var pm in PMs)
            {
                if (!alreadySentToPMIds.Contains(pm.UserId))
                {
                    alreadySentToPMIds.Add(pm.UserId);
                }
            }
        }

        [HttpGet]
        public async Task<List<GetMyRequestDto>> GetAllRequestByUserIdForTeamMember(DateTime? startDate, DateTime? endDate, int userId, int? status, RequestType? type = null, DayType? dayType = null)
        {
            RequestStatus[] arrayAbsenceStatus = new RequestStatus[] { RequestStatus.Pending, RequestStatus.Pending, RequestStatus.Approved, RequestStatus.Rejected };
            var query = from u in WorkScope.GetAll<AbsenceDayRequest>()
                        join t in WorkScope.GetAll<AbsenceDayDetail>()
                        .Where(s => !type.HasValue || type.Value < 0 || s.Request.Type == type.Value)
                        .WhereIf(dayType.HasValue && dayType.Value > 0, s => s.DateType == dayType.Value)
                        .Where(s => !status.HasValue || status.Value < 0 ||
                            (status.Value == 0 ? (s.Request.Status == RequestStatus.Pending || s.Request.Status == RequestStatus.Approved) :
                            s.Request.Status == arrayAbsenceStatus[status.Value]))
                        .Where(s => !startDate.HasValue || s.DateAt >= startDate)
                        .Where(s => !endDate.HasValue || s.DateAt <= endDate)
                        .Where(s => s.Request.UserId == userId)
                        on u.Id equals t.RequestId
                        select new GetMyRequestDto
                        {
                            Id = u.Id,
                            DayOffName = u.DayOffType.Name,
                            FullName = u.User.FullName,
                            UserId = u.UserId,
                            Reason = u.Reason,
                            Status = u.Status,
                            Type = u.Type,
                            Detail = new RequestDetailDto
                            {
                                Id = t.Id,
                                DateAt = t.DateAt.ToString("yyyy-MM-dd"),
                                DateType = t.DateType,
                                Hour = t.Hour,
                                AbsenceTime = t.AbsenceTime
                            }
                        };
            return await query.ToListAsync();
        }

        private async System.Threading.Tasks.Task checkPMOfUser(long PMId, long userId)
        {
            var isViewBranch = await IsGrantedAsync(Ncc.Authorization.PermissionNames.AbsenceDayByProject_ViewByBranch);

            var userInProjectIds = await WorkScope.GetAll<ProjectUser>()
                .Where(s => s.UserId == userId)
                .Select(s => s.ProjectId).Distinct()
                .ToListAsync();

            var pmInProjectIds = await WorkScope.GetAll<ProjectUser>()
                .Where(s => s.UserId == PMId && s.Type == ProjectUserType.PM)
                .Select(s => s.ProjectId)
                .Distinct()
                .ToListAsync();
            if (!pmInProjectIds.Intersect(userInProjectIds).Any() && !isViewBranch)
            {
                throw new UserFriendlyException(string.Format("You aren't PM of this user"));
            }
        }

        [HttpGet]
        public async Task<List<GetMyRequestDto>> GetAllRequestByUserId(DateTime? startDate, DateTime? endDate, int userId, int? status, RequestType? type = null, DayType? dayType = null)
        {
            await checkPMOfUser(AbpSession.UserId.Value, userId);
            return await GetAllRequestByUserIdForTeamMember(startDate, endDate, userId, status, type, dayType);
        }

        [HttpGet]
        public List<GetProjectAbsenceDayRequestDto> GetUserRequestByDate(DateTime dateAt, int userId)
        {
            var query = WorkScope.GetAll<AbsenceDayDetail>()
                  .Where(s => s.DateAt == dateAt)
                  .Where(s => s.Request.UserId == userId)
                  .Select(s => new GetProjectAbsenceDayRequestDto
                  {
                      Id = s.Request.Id,
                      UserId = s.Request.UserId,
                      AvatarPath = s.Request.User.AvatarPath,
                      Branch = s.Request.User.Branch != null ? s.Request.User.Branch.DisplayName : "",
                      Sex = s.Request.User.Sex,
                      FullName = s.Request.User.FullName,
                      Name = s.Request.User.Name,
                      //Level = s.Request.User.Level,
                      Type = s.Request.User.Type,
                      DateAt = s.DateAt,
                      DateType = s.DateType,
                      DayOffName = s.Request.DayOffType.Name,
                      Hour = s.Hour,
                      Reason = s.Request.Reason,
                      Status = s.Request.Status,
                      ShortName = s.Request.User.Name,
                      LeavedayType = s.Request.Type,
                      AbsenceTime = s.AbsenceTime
                  });
            return query.ToList();
        }

        public async Task<List<GetRequestOfUserDto>> GetAllRequestOfUserByDate(DateTime dateAt)
        {
            var query = WorkScope.All<AbsenceDayDetail>()
                  .Where(s => s.DateAt == dateAt)
                  .Where(s => s.Request.UserId == AbpSession.UserId.Value)
                  .Select(s => new GetRequestOfUserDto
                  {
                      Id = s.Request.Id,
                      UserId = s.Request.UserId,
                      DateAt = s.DateAt,
                      DateType = s.DateType,
                      DayOffName = s.Request.DayOffType.Name,
                      Hour = s.Hour,
                      Reason = s.Request.Reason,
                      Status = s.Request.Status,
                      LeavedayType = s.Request.Type,
                      AbsenceTime = s.AbsenceTime,
                  });

            return await query.ToListAsync();
        }
        [HttpDelete]
        [AbpAuthorize(Ncc.Authorization.PermissionNames.MyAbsenceDay_CancelRequest)]
        public async System.Threading.Tasks.Task CancelRequest(EntityDto<long> input)
        {
            var absDetail = await WorkScope.GetAll<AbsenceDayDetail>()
                    .Where(s => s.RequestId == input.Id)
                    .Select(s => new
                    {
                        s.Id,
                        s.RequestId,
                        s.DateAt,
                        RequestType = s.Request.Type,
                        UserId = s.Request.UserId
                    }).FirstOrDefaultAsync();

            if (absDetail != null)
            {
                if (absDetail.UserId != AbpSession.UserId.Value)
                {
                    throw new UserFriendlyException("You are not authorized to cancel another user's request.");
                }

                if (absDetail.DateAt.Date < DateTimeUtils.GetNow().Date)
                {
                    throw new UserFriendlyException("You can't cancel request in the PAST! Contact your PM to reject it");
                }

                if (absDetail.RequestType == RequestType.Off)
                {
                    var hasActiveHalfDayRemoteOrOffice = await WorkScope.GetAll<AbsenceDayDetail>()
                        .Where(d => d.Request.UserId == absDetail.UserId
                            && d.DateAt.Date == absDetail.DateAt.Date
                            && (d.Request.Type == RequestType.Remote || d.Request.Type == RequestType.WorkAtOffice)
                            && (d.DateType == DayType.Morning || d.DateType == DayType.Afternoon)
                            && d.Request.Status != RequestStatus.Rejected)
                        .AnyAsync();

                    if (hasActiveHalfDayRemoteOrOffice)
                    {
                        throw new UserFriendlyException($"Cannot cancel Off request because there is a half-day Remote/Work at Office request on {absDetail.DateAt:dd/MM/yyyy}. Please cancel the Remote/Work at Office request first.");
                    }
                }

                await WorkScope.GetRepo<AbsenceDayRequest>().DeleteAsync(absDetail.RequestId);
                await WorkScope.GetRepo<AbsenceDayDetail>().DeleteAsync(absDetail.Id);
            }
        }

        [HttpPost]
        public async System.Threading.Tasks.Task NotifyApproveRequestOffToPM(InputRequestDto input)
        {
            string notifyToChannels = SettingManager.GetSettingValueForApplication(AppSettingNames.ApproveRequestOffNotifyToChannels);
            if (string.IsNullOrEmpty(notifyToChannels))
            {
                throw new UserFriendlyException("Config App.ApproveRequestOffNotifyToChannels is null or empty.");
            }

            string[] arrListChannel = notifyToChannels.Split(',');
            int countListChannel = arrListChannel.Count();

            if (countListChannel <= 0)
            {
                throw new UserFriendlyException($"The list of notify channels is null or empty. Please contact the administrator to check the config");
            }

            var allRequestForUsers = await GetAllRequestForUser(input);

            var listRequestOff = allRequestForUsers
                .Select(s => new RequestAddDto
                {
                    DateAt = s.DateAt,
                    DateType = s.DateType,
                    FullName = s.FullName,
                    RequestType = s.LeavedayType,
                    UserId = s.UserId
                }).ToList();

            _approveRequestOffServices.NotifyRequestOffPending(listRequestOff, notifyToChannels);
        }

        private void FillTeamWorkingCalender(ExcelPackage excelPackageIn, List<GetRequestDto> ListGetRequestInput)
        {
            var sheet = excelPackageIn.Workbook.Worksheets[0];
            var rowIndex = 4;
            var dateTimeFormat = "dd/MM/yyyy HH:mm:ss";
            foreach (var item in ListGetRequestInput)
            {
                sheet.Cells[1, 1].Value = "Data Team Working Calendar with Day Of Type : " + item.LeavedayType;
                sheet.Cells[rowIndex, 1].Value = rowIndex - 3;
                sheet.Cells[rowIndex, 2].Value = item.FullName;
                sheet.Cells[rowIndex, 3].Value = item.EmailAddress;
                sheet.Cells[rowIndex, 4].Value = item.LeavedayType;
                sheet.Cells[rowIndex, 5].Value = item.DateType;
                sheet.Cells[rowIndex, 6].Value = item.TimesheetStatus;
                sheet.Cells[rowIndex, 7].Value = item.CreateTime.ToString(dateTimeFormat);
                sheet.Cells[rowIndex, 8].Value = item.DateAt.ToString(dateTimeFormat);
                sheet.Cells[rowIndex, 9].Value = item.LastModificationTime.HasValue ? item.LastModificationTime.Value.ToString(dateTimeFormat) : "";
                //if (item.LastModificationTime.HasValue) {
                //    sheet.Cells[rowIndex, 8].Value = item.LastModificationTime.Value.ToString(dateTimeFormat); 
                //}
                sheet.Cells[rowIndex, 9].Value = item.LastModifierUserName != null ? item.LastModifierUserName : "";
                rowIndex++;

            }
        }

        [HttpPost]
        [AbpAuthorize(Ncc.Authorization.PermissionNames.AbsenceDayOfTeam_ExportTeamWorkingCalender)]
        public async Task<FileBase64Dto> ExportTeamWorkingCalender(InputRequestDto input)
        {
            try
            {
                var listTeamWorkCalender = GetAllRequestForUser(input).Result.ToList();

                var templateFilePath = Path.Combine(TemplateFolder, "ExportTeamWorkingCalender.xlsx");

                using (var memoryStream = new MemoryStream(File.ReadAllBytes(templateFilePath)))
                {
                    using (var excelPackageIn = new ExcelPackage(memoryStream))
                    {
                        FillTeamWorkingCalender(excelPackageIn, listTeamWorkCalender);
                        string fileBase64 = Convert.ToBase64String(excelPackageIn.GetAsByteArray());
                        Logger.Info("ExportTeamWorkingCalender - Exported successfully.");
                        return new FileBase64Dto
                        {
                            FileName = "Template",
                            FileType = MimeTypeNames.ApplicationVndOpenxmlformatsOfficedocumentSpreadsheetmlSheet,
                            Base64 = fileBase64
                        };
                    }
                }
            }
            catch (Exception ex)
            {
                //throw new LoggerException("Error in the handling when using function Export Team Working Calender", ex);
                Logger.Error("Error in handling when using function ExportTeamWorkingCalender : ", ex);
                throw;
            }
        }
        private async Task<Expression<Func<AbsenceDayDetail, bool>>> GetWithBranchAndActiveMembersPredicate(List<long> projectIds)
        {
            // Check for permission and get branchId from current user
            var isViewBranch = await IsGrantedAsync(Ncc.Authorization.PermissionNames.AbsenceDayByProject_ViewByBranch);

            var branchIdByPM = await WorkScope.GetAll<User>()
                .Where(s => s.Id == AbpSession.UserId)
                .Select(s => s.BranchId).FirstOrDefaultAsync();

            var predicate = PredicateBuilder.New<AbsenceDayDetail>();

            // Early return if no projectId provided
            if (!projectIds.Any())
            {
                // Add filter for absence detail with the same current user branch
                if (isViewBranch)
                    return predicate.And(s => s.Request.User.BranchId == branchIdByPM);
                return predicate;
            }

            var activeMemberIds = await WorkScope.GetAll<ProjectUser>()
                .Where(s => projectIds.Contains(s.ProjectId))
                .Where(s => s.Type != ProjectUserType.DeActive)
                .Select(s => s.UserId).Distinct().ToListAsync();

            if (isViewBranch)
            {
                predicate.And(s => s.Request.User.BranchId == branchIdByPM || activeMemberIds.Contains(s.Request.UserId));
            }
            else
            {
                predicate.And(s => activeMemberIds.Contains(s.Request.UserId));
            }

            return predicate;
        }

        [HttpPost]
        public async Task<List<CountRequestDto>> GetCountRequestForUser(InputRequestDto input)
        {
            RequestStatus[] arrayAbsenceStatus = new RequestStatus[] { RequestStatus.Pending, RequestStatus.Pending, RequestStatus.Approved, RequestStatus.Rejected };
            var predicate = await GetWithBranchAndActiveMembersPredicate(input.projectIds);

            if (input.type.Value == RequestType.Remote && input.remoteOfWeek.HasValue)
            {
                var query = WorkScope.GetAll<AbsenceDayDetail>()
                    .Where(s => s.DateAt >= input.startDate && s.DateAt <= input.endDate)
                    .Where(predicate)
                    .Where(s => !input.status.HasValue || input.status.Value < 0 ||
                            (input.status.Value == 0 ? (s.Request.Status == RequestStatus.Pending || s.Request.Status == RequestStatus.Approved) :
                            s.Request.Status == arrayAbsenceStatus[input.status.Value]))
                    .Where(s => !input.type.HasValue || input.type.Value < 0 || s.Request.Type == input.type.Value)
                    .WhereIf(input.dayType.HasValue && input.dayType.Value > 0, s => s.DateType == input.dayType.Value)
                    .WhereIf(input.BranchId.HasValue, s => s.Request.User.BranchId == input.BranchId)
                    .Where(s => string.IsNullOrWhiteSpace(input.name) || s.Request.User.EmailAddress.Contains(input.name))
                    .Where(s => input.dayOffTypeId < 0 || s.Request.DayOffTypeId == input.dayOffTypeId);

                var absenceDetails = await query
                    .Select(s => new
                    {
                        s.DateAt,
                        s.CreatorUserId,
                        s.Request.Type,
                        AbsenceType = s.AbsenceTime ?? OnDayType.None
                    })
                    .ToListAsync();

                // Group elements by CreatorUserId
                // & the first date of DateAt's week (to determine which week this DateAt falls in)
                var weeklyAbsences = absenceDetails
                    .GroupBy(s => new
                    {
                        WeekStartDate = DateTimeUtils.FirstDayOfWeek(s.DateAt),
                        s.CreatorUserId
                    })
                    .Where(g => g.Count() == input.remoteOfWeek.Value)
                    .SelectMany(g => g) // Flatten groups
                    .ToList();

                var result = weeklyAbsences
                    .GroupBy(s => new { s.DateAt, s.Type, s.AbsenceType })
                    .Select(g => new CountRequestDto
                    {
                        Date = g.Key.DateAt,
                        Type = g.Key.Type,
                        Count = g.Count(),
                        AbsenceType = g.Key.AbsenceType
                    })
                    .ToList();

                return result;
            }
            else
            {
                var query = from s in WorkScope.GetAll<AbsenceDayDetail>()
                .Where(s => s.DateAt >= input.startDate)
                .Where(s => s.DateAt.Date <= input.endDate)
                .Where(predicate)
                .Where(s => !input.status.HasValue || input.status.Value < 0 ||
                        (input.status.Value == 0 ? (s.Request.Status == RequestStatus.Pending || s.Request.Status == RequestStatus.Approved) :
                        s.Request.Status == arrayAbsenceStatus[input.status.Value]))
                .Where(s => !input.type.HasValue || input.type.Value < 0 || s.Request.Type == input.type.Value)
                .WhereIf(input.dayType.HasValue && input.dayType.Value > 0, s => s.DateType == input.dayType.Value)
                .WhereIf(input.BranchId.HasValue, s => s.Request.User.BranchId == input.BranchId)
                .Where(s => string.IsNullOrWhiteSpace(input.name) || s.Request.User.EmailAddress.Contains(input.name))
                .Where(s => input.dayOffTypeId < 0 || s.Request.DayOffTypeId == input.dayOffTypeId)
                .GroupBy(s => new { s.DateAt, s.Request.Type, AbsenceType = s.AbsenceTime ?? OnDayType.None })
                            select new CountRequestDto
                            {
                                Date = s.Key.DateAt,
                                Type = s.Key.Type,
                                Count = s.Count(),
                                AbsenceType = s.Key.AbsenceType
                            };

                var result = query.ToList();
                return result;
            }
        }

        [HttpGet]
        [AbpAuthorize(Ncc.Authorization.PermissionNames.Admin)]
        public async Task<GetRequestOffViolationResultDto> GetRequestOffViolationByDate(DateTime date)
        {
            // Step 1: Find users who have an off request on the input date
            var requestsOnDate = await WorkScope.GetAll<AbsenceDayDetail>()
                .Where(s => s.DateAt.Date == date.Date)
                .Where(s => s.Request.Type == RequestType.Off)
                .Where(s => s.Request.Status != RequestStatus.Rejected)
                .Select(s => new
                {
                    s.RequestId,
                    UserId = s.Request.UserId,
                    FullName = s.Request.User.FullName,
                    EmailAddress = s.Request.User.EmailAddress,
                    RequestCreatedAt = s.Request.CreationTime
                })
                .ToListAsync();

            if (!requestsOnDate.Any())
                return new GetRequestOffViolationResultDto();

            var userIds = requestsOnDate.Select(x => x.UserId).Distinct().ToList();

            // Step 2: Fetch off days within ±3 days of input date to find consecutive blocks.
            // 3 days is sufficient for any realistic consecutive off period.
            var windowStart = date.Date.AddDays(-3);
            var windowEnd = date.Date.AddDays(3);

            var allOffDaysForUsers = await WorkScope.GetAll<AbsenceDayDetail>()
                .Where(s => userIds.Contains(s.Request.UserId))
                .Where(s => s.Request.Type == RequestType.Off)
                .Where(s => s.Request.Status != RequestStatus.Rejected)
                .Where(s => s.DateAt.Date >= windowStart && s.DateAt.Date <= windowEnd)
                .Select(s => new { UserId = s.Request.UserId, DateAt = s.DateAt.Date })
                .ToListAsync();

            var result = new GetRequestOffViolationResultDto();
            var processedUserIds = new HashSet<long>();

            foreach (var req in requestsOnDate)
            {
                if (!processedUserIds.Add(req.UserId))
                    continue;

                var userOffDates = allOffDaysForUsers
                    .Where(x => x.UserId == req.UserId)
                    .Select(x => x.DateAt)
                    .Distinct()
                    .OrderBy(x => x)
                    .ToList();

                // Find the consecutive block of off days that contains the input date
                var block = GetConsecutiveOffBlock(userOffDates, date.Date);
                int totalDays = block.Count;
                DateTime earliestDate = block.Min();

                // ≤ 2 days: deadline = earliestDate - 2  (must request 3 days before)
                // > 2 days: deadline = earliestDate - 6  (must request 7 days before)
                int noticeDays = totalDays <= 2 ? 3 : 7;
                var deadline = earliestDate.AddDays(-(noticeDays - 1));

                if (req.RequestCreatedAt.Date <= deadline.Date)
                    continue;

                var violationItem = new RequestOffViolationItemDto
                {
                    RequestId = req.RequestId,
                    UserId = req.UserId,
                    FullName = req.FullName,
                    EmailAddress = req.EmailAddress,
                    RequestCreatedAt = req.RequestCreatedAt,
                    DeadlineAt = deadline,
                    TotalOffDays = totalDays,
                    OffDates = block
                };

                if (totalDays <= 2)
                    result.TwoOrLessDaysViolations.Add(violationItem);
                else
                    result.MoreThanTwoDaysViolations.Add(violationItem);
            }

            return result;
        }

        private List<DateTime> GetConsecutiveOffBlock(List<DateTime> sortedDates, DateTime targetDate)
        {
            if (!sortedDates.Contains(targetDate))
                return new List<DateTime> { targetDate };

            int targetIndex = sortedDates.IndexOf(targetDate);

            int start = targetIndex;
            while (start > 0 && sortedDates[start].AddDays(-1) == sortedDates[start - 1])
                start--;

            int end = targetIndex;
            while (end < sortedDates.Count - 1 && sortedDates[end].AddDays(1) == sortedDates[end + 1])
                end++;

            return sortedDates.GetRange(start, end - start + 1);
        }

        [HttpPost]
        public async Task<List<GetRequestDto>> GetAllRequestForUserByDay(InputRequestDtoForDay input)
        {
            var qUser = WorkScope.All<User>().Select(s => new
            {
                s.Id,
                s.FullName
            });

            RequestStatus[] arrayAbsenceStatus = new RequestStatus[] { RequestStatus.Pending, RequestStatus.Pending, RequestStatus.Approved, RequestStatus.Rejected };
            var predicate = await GetWithBranchAndActiveMembersPredicate(input.projectIds);

            // Adjust start and end dates to ensure proper week calculations
            var startDate = DateTimeUtils.FirstDayOfWeek(input.date);
            var endDate = DateTimeUtils.LastDayOfWeek(input.date);

            var result = await (from s in WorkScope.GetAll<AbsenceDayDetail>()
                  .Where(s => s.DateAt >= startDate && s.DateAt <= endDate)
                  .Where(predicate)
                  .Where(s => !input.status.HasValue || input.status.Value < 0 ||
                           (input.status.Value == 0 ? (s.Request.Status == RequestStatus.Pending || s.Request.Status == RequestStatus.Approved) :
                           s.Request.Status == arrayAbsenceStatus[input.status.Value]))
                  .Where(s => !input.type.HasValue || input.type.Value < 0 || s.Request.Type == input.type.Value)
                  .WhereIf(input.dayType.HasValue && input.dayType.Value > 0, s => s.DateType == input.dayType.Value)
                  .WhereIf(input.BranchId.HasValue, s => s.Request.User.BranchId == input.BranchId)
                  .Where(s => string.IsNullOrWhiteSpace(input.name) || s.Request.User.EmailAddress.Contains(input.name))
                  .Where(s => input.dayOffTypeId < 0 || s.Request.DayOffTypeId == input.dayOffTypeId)
                                join u in qUser on s.Request.LastModifierUserId equals u.Id into updatedUser
                                join cu in qUser on s.CreatorUserId equals cu.Id into cuu
                                select new GetRequestDto
                                {
                                    Id = s.Request.Id,
                                    UserId = s.Request.UserId,
                                    AvatarPath = s.Request.User.AvatarPath,
                                    Sex = s.Request.User.Sex,
                                    FullName = s.Request.User.FullName,
                                    Name = s.Request.User.Name,
                                    Type = s.Request.User.Type,
                                    DateAt = s.DateAt,
                                    DateType = s.DateType,
                                    DayOffName = s.Request.DayOffType.Name,
                                    Hour = s.Hour,
                                    Status = s.Request.Status,
                                    ShortName = s.Request.User.Name,
                                    LeavedayType = s.Request.Type,
                                    BranchDisplayName = s.Request.User.Branch.DisplayName,
                                    BranchColor = s.Request.User.Branch.Color,
                                    AbsenceTime = s.AbsenceTime,
                                    CreateTime = s.CreationTime,
                                    CreateBy = cuu.Select(x => x.FullName).FirstOrDefault(),
                                    LastModificationTime = s.Request.LastModificationTime,
                                    LastModifierUserName = updatedUser.Select(x => x.FullName).FirstOrDefault(),
                                }).ToListAsync();
            if (input.type.Value == RequestType.Remote && input.remoteOfWeek.HasValue && input.remoteOfWeek.Value > 0)
            {
                // Group elements by CreatorUserId
                result = result.GroupBy(s => s.UserId)
                    .Where(g => g.Count() == input.remoteOfWeek.Value)
                    .SelectMany(g => g) // Flatten groups
                    .Where(s => s.DateAt == input.date)
                    .ToList();
            }
            else
            {
                result = result.Where(s => s.DateAt == input.date).ToList();
            }

            var dictUserProjectInfos = await DictUserProjectInfos(result.Select(s => s.UserId));

            result.ForEach(s =>
            {
                s.ProjectInfos = dictUserProjectInfos.ContainsKey(s.UserId) ? dictUserProjectInfos[s.UserId] : default;
            });

            return result;
        }
    }
}

