using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using TeamExpense.Api.Auth;
using TeamExpense.Api.Background;
using TeamExpense.Api.Data;
using TeamExpense.Api.Domain;
using TeamExpense.Api.Dtos;
using TeamExpense.Api.Services;
using TeamExpense.Tests.Infrastructure;

namespace TeamExpense.Tests.IntegrationTests;

public sealed class DynamicOnboardingTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public async Task RegisterCompany_ValidInput_ProvisionsCompanyAndAdmin_ReturnsJwtWithoutPasswordHash()
    {
        await using var factory = TeamExpenseApiFactory.Create(disableOutboxWorker: true);
        await factory.InitializeAsync();

        using var anonClient = factory.CreateClient();
        var response = await anonClient.PostAsJsonAsync("/api/companies/register", new
        {
            companyName = "  Alpha Robotics Inc  ",
            adminName = "  Dana Admin ",
            email = "  Dana.Admin@Alpha.EXAMPLE ",
            password = "SuperSecurePassword123!"
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var rawJson = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("passwordHash", rawJson, StringComparison.OrdinalIgnoreCase);

        var body = JsonSerializer.Deserialize<RegisterCompanyResponse>(rawJson, JsonOptions);
        Assert.NotNull(body);
        Assert.NotEqual(Guid.Empty, body.Company.Id);
        Assert.StartsWith("alpha-robotics-inc-", body.Company.Slug, StringComparison.Ordinal);
        Assert.Equal("Alpha Robotics Inc", body.Company.Name);
        Assert.True(body.Company.IsActive);

        Assert.Equal(body.Company.Id, body.Admin.CompanyId);
        Assert.Equal("dana.admin@alpha.example", body.Admin.Email);
        Assert.Equal("Dana Admin", body.Admin.DisplayName);
        Assert.Equal(AppPermissions.CompanyAdmin, body.Admin.Role);
        Assert.Contains(AppPermissions.CompanyAdmin, body.Admin.Permissions);
        Assert.Contains(AppPermissions.Approver, body.Admin.Permissions);
        Assert.False(string.IsNullOrWhiteSpace(body.AccessToken));
        Assert.Equal("Bearer", body.TokenType);

        // Verify password is stored hashed (never plaintext) in SQLite.
        await using (var sysDb = factory.CreateSystemDbContext())
        {
            var persistedUser = await sysDb.Users.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(u => u.Id == body.Admin.Id);
            Assert.False(string.IsNullOrWhiteSpace(persistedUser.PasswordHash));
            Assert.NotEqual("SuperSecurePassword123!", persistedUser.PasswordHash);
        }

        // Verify authenticated company/user profile endpoints reflect server-derived JWT identity.
        using var adminClient = factory.CreateBearerClient(body.AccessToken);
        var companyMe = await adminClient.GetFromJsonAsync<CompanyResponse>("/api/companies/me", JsonOptions);
        Assert.NotNull(companyMe);
        Assert.Equal(body.Company.Id, companyMe.Id);
        Assert.Equal("Alpha Robotics Inc", companyMe.Name);

        var authMe = await adminClient.GetFromJsonAsync<CurrentUserResponse>("/api/auth/me", JsonOptions);
        Assert.NotNull(authMe);
        Assert.Equal(body.Admin.Id, authMe.UserId);
        Assert.Equal(body.Company.Id, authMe.CompanyId);
        Assert.Equal("dana.admin@alpha.example", authMe.Email);
        Assert.Contains(AppPermissions.CompanyAdmin, authMe.Permissions);
        Assert.Contains(AppPermissions.Approver, authMe.Permissions);
    }

    [Theory]
    [InlineData("", "Dana", "dana@alpha.example", "Password123!")]
    [InlineData("Alpha", "   ", "dana@alpha.example", "Password123!")]
    [InlineData("Alpha", "Dana", "not-an-email", "Password123!")]
    [InlineData("Alpha", "Dana", "dana@invalid", "Password123!")]
    [InlineData("Alpha", "Dana", "dana@alpha.example", "short")]
    public async Task RegisterCompany_InvalidInputs_Return400ProblemDetails(
        string companyName,
        string adminName,
        string email,
        string password)
    {
        await using var factory = TeamExpenseApiFactory.Create(disableOutboxWorker: true);
        await factory.InitializeAsync();

        using var anonClient = factory.CreateClient();
        var response = await anonClient.PostAsJsonAsync("/api/companies/register", new
        {
            companyName,
            adminName,
            email,
            password
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task RegisterCompany_WhenAdminUserInsertFails_RollsBackCompanyAtomically()
    {
        var interceptor = new FailUserInsertInterceptor();

        await using var factory = TeamExpenseApiFactory.Create(
            disableOutboxWorker: true,
            configureTestServices: services =>
            {
                services.RemoveAll<DbContextOptions<AppDbContext>>();
                services.AddDbContext<AppDbContext>((sp, options) =>
                {
                    options.UseSqlite($"Data Source={interceptor.DatabasePath}");
                    options.AddInterceptors(
                        sp.GetRequiredService<SqlitePragmaInterceptor>(),
                        interceptor);
                }, optionsLifetime: ServiceLifetime.Singleton);
            });

        interceptor.DatabasePath = factory.DatabasePath;
        await factory.InitializeAsync();

        int companiesBefore;
        int usersBefore;
        await using (var sysDb = factory.CreateSystemDbContext())
        {
            companiesBefore = await sysDb.Companies.IgnoreQueryFilters().CountAsync();
            usersBefore = await sysDb.Users.IgnoreQueryFilters().CountAsync();
        }

        interceptor.ArmFailure();
        using var anonClient = factory.CreateClient();
        var response = await anonClient.PostAsJsonAsync("/api/companies/register", new
        {
            companyName = "Atomic Rollback Corp",
            adminName = "Atomic Admin",
            email = "atomic@rollback.example",
            password = "Password123!"
        });

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);

        await using (var sysDbAfter = factory.CreateSystemDbContext())
        {
            Assert.Equal(companiesBefore, await sysDbAfter.Companies.IgnoreQueryFilters().CountAsync());
            Assert.Equal(usersBefore, await sysDbAfter.Users.IgnoreQueryFilters().CountAsync());
            Assert.False(await sysDbAfter.Companies.IgnoreQueryFilters()
                .AnyAsync(c => c.Name == "Atomic Rollback Corp"));
        }
    }

    [Fact]
    public async Task RegisterCompany_DuplicateEmail_Returns409ConflictWithoutCreatingOrphanCompany()
    {
        await using var factory = TeamExpenseApiFactory.Create(disableOutboxWorker: true);
        await factory.InitializeAsync();

        using var anonClient = factory.CreateClient();

        var first = await anonClient.PostAsJsonAsync("/api/companies/register", new
        {
            companyName = "First Co",
            adminName = "First Admin",
            email = "shared.admin@company.example",
            password = "Password123!"
        });
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);

        // Case/whitespace variation of same email -> 409 Conflict
        var duplicate = await anonClient.PostAsJsonAsync("/api/companies/register", new
        {
            companyName = "Second Co",
            adminName = "Second Admin",
            email = "  SHARED.ADMIN@COMPANY.EXAMPLE ",
            password = "Password123!"
        });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        var problem = await duplicate.Content.ReadFromJsonAsync<ProblemDetails>(JsonOptions);
        Assert.Equal(409, problem?.Status);

        // Existing seeded email -> 409 Conflict
        var seededDup = await anonClient.PostAsJsonAsync("/api/companies/register", new
        {
            companyName = "Third Co",
            adminName = "Alice Clone",
            email = "ALICE@ACME.EXAMPLE",
            password = "Password123!"
        });
        Assert.Equal(HttpStatusCode.Conflict, seededDup.StatusCode);

        await using var sysDb = factory.CreateSystemDbContext();
        Assert.False(await sysDb.Companies.IgnoreQueryFilters().AnyAsync(c => c.Name == "Second Co"));
        Assert.False(await sysDb.Companies.IgnoreQueryFilters().AnyAsync(c => c.Name == "Third Co"));
    }

    [Fact]
    public async Task Login_IssuesOneHourValidatedJwt_RejectsBadCredentialsAndInactiveUsers()
    {
        await using var factory = TeamExpenseApiFactory.Create(disableOutboxWorker: true);
        await factory.InitializeAsync();

        var registered = await RegisterCompanyHelperAsync(
            factory, "Login Corp", "Lina Admin", "lina@login.example", "CorrectPass123!");

        using var anonClient = factory.CreateClient();

        // Wrong password -> generic 401
        var wrongPassword = await anonClient.PostAsJsonAsync("/api/auth/login", new
        {
            email = "lina@login.example",
            password = "WrongPassword!"
        });
        Assert.Equal(HttpStatusCode.Unauthorized, wrongPassword.StatusCode);
        var wrongPwdProblem = await wrongPassword.Content.ReadFromJsonAsync<ProblemDetails>(JsonOptions);
        Assert.Equal(401, wrongPwdProblem?.Status);
        Assert.Equal("Invalid email or password.", wrongPwdProblem?.Detail);

        // Unknown email -> identical generic 401
        var unknownUser = await anonClient.PostAsJsonAsync("/api/auth/login", new
        {
            email = "missing@login.example",
            password = "WrongPassword!"
        });
        Assert.Equal(HttpStatusCode.Unauthorized, unknownUser.StatusCode);
        var unknownProblem = await unknownUser.Content.ReadFromJsonAsync<ProblemDetails>(JsonOptions);
        Assert.Equal("Invalid email or password.", unknownProblem?.Detail);

        // Valid login (mixed-case email) -> 200 OK with 1-hour JWT containing claims
        var loginResp = await anonClient.PostAsJsonAsync("/api/auth/login", new
        {
            email = "  LINA@LOGIN.EXAMPLE ",
            password = "CorrectPass123!"
        });
        Assert.Equal(HttpStatusCode.OK, loginResp.StatusCode);
        var auth = await loginResp.Content.ReadFromJsonAsync<AuthResponse>(JsonOptions);
        Assert.NotNull(auth);
        Assert.Equal("Bearer", auth.TokenType);
        Assert.InRange((auth.ExpiresAtUtc - DateTime.UtcNow).TotalMinutes, 58, 61);

        var jwt = new JsonWebTokenHandler().ReadJsonWebToken(auth.AccessToken);
        Assert.Equal(registered.Admin.Id.ToString(), jwt.GetClaim(HttpTenantContext.UserIdClaimType).Value);
        Assert.Equal(registered.Company.Id.ToString(), jwt.GetClaim(HttpTenantContext.CompanyIdClaimType).Value);
        var tokenPermissions = jwt.Claims.Where(c => c.Type == HttpTenantContext.PermissionClaimType).Select(c => c.Value).ToArray();
        Assert.Contains(AppPermissions.CompanyAdmin, tokenPermissions);
        Assert.Contains(AppPermissions.Approver, tokenPermissions);

        // Seeded demo users in Development can also log in via password
        var seededLogin = await anonClient.PostAsJsonAsync("/api/auth/login", new
        {
            email = "bob@acme.example",
            password = TeamExpenseApiFactory.DemoSeedPassword
        });
        Assert.Equal(HttpStatusCode.OK, seededLogin.StatusCode);
        var seededAuth = await seededLogin.Content.ReadFromJsonAsync<AuthResponse>(JsonOptions);
        Assert.Equal(DemoSeedIds.AcmeCompanyId, seededAuth!.User.CompanyId);
        Assert.Contains(AppPermissions.Approver, seededAuth.User.Permissions);

        // Tampered, wrong-issuer, wrong-audience, and expired JWT tokens are rejected with 401
        var handler = new JsonWebTokenHandler();
        var validKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TeamExpenseApiFactory.TestJwtSigningKey));
        var wrongKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes("completely-different-256-bit-signing-key-for-negative-tests"));

        var wrongSigToken = CreateCustomJwt(handler, wrongKey, "TeamExpense.Api", "TeamExpense.Client",
            DateTime.UtcNow.AddMinutes(30), registered.Admin.Id, registered.Company.Id);
        var wrongIssuerToken = CreateCustomJwt(handler, validKey, "Wrong.Issuer", "TeamExpense.Client",
            DateTime.UtcNow.AddMinutes(30), registered.Admin.Id, registered.Company.Id);
        var wrongAudienceToken = CreateCustomJwt(handler, validKey, "TeamExpense.Api", "Wrong.Audience",
            DateTime.UtcNow.AddMinutes(30), registered.Admin.Id, registered.Company.Id);
        var expiredToken = CreateCustomJwt(handler, validKey, "TeamExpense.Api", "TeamExpense.Client",
            DateTime.UtcNow.AddMinutes(-2), registered.Admin.Id, registered.Company.Id);

        foreach (var badToken in new[] { wrongSigToken, wrongIssuerToken, wrongAudienceToken, expiredToken })
        {
            using var badClient = factory.CreateBearerClient(badToken);
            Assert.Equal(HttpStatusCode.Unauthorized, (await badClient.GetAsync("/api/auth/me")).StatusCode);
        }

        // Deactivate user -> both login AND previously issued active JWT are rejected with 401
        await using (var sysDb = factory.CreateSystemDbContext())
        {
            await sysDb.Users.IgnoreQueryFilters()
                .Where(u => u.Id == registered.Admin.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.IsActive, false));
        }

        var inactiveLogin = await anonClient.PostAsJsonAsync("/api/auth/login", new
        {
            email = "lina@login.example",
            password = "CorrectPass123!"
        });
        Assert.Equal(HttpStatusCode.Unauthorized, inactiveLogin.StatusCode);

        using var activeTokenClient = factory.CreateBearerClient(auth.AccessToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await activeTokenClient.GetAsync("/api/auth/me")).StatusCode);
    }

    [Fact]
    public async Task InvitationsAndEmployeeOnboarding_WorkEndToEnd_AndEnforcePermissionsAndSingleUse()
    {
        await using var factory = TeamExpenseApiFactory.Create(disableOutboxWorker: true);
        await factory.InitializeAsync();

        var company = await RegisterCompanyHelperAsync(
            factory, "Beacon Systems", "Bea Admin", "bea@beacon.example", "Password123!");
        using var adminClient = factory.CreateBearerClient(company.AccessToken);

        // CompanyAdmin creates Employee invitation (raw code returned, ONLY SHA-256 hash stored in DB)
        var inviteResp = await adminClient.PostAsJsonAsync("/api/companies/invitations", new
        {
            email = "  Evan.Worker@Beacon.EXAMPLE ",
            permission = "employee"
        });
        Assert.Equal(HttpStatusCode.Created, inviteResp.StatusCode);
        var invitation = await inviteResp.Content.ReadFromJsonAsync<CreateInvitationResponse>(JsonOptions);
        Assert.NotNull(invitation);
        Assert.Equal(company.Company.Id, invitation.CompanyId);
        Assert.Equal("evan.worker@beacon.example", invitation.Email);
        Assert.Equal(AppPermissions.Employee, invitation.Permission);
        Assert.InRange((invitation.ExpiresAtUtc - invitation.CreatedAtUtc).TotalHours, 23.9, 24.1);

        await using (var sysDb = factory.CreateSystemDbContext())
        {
            var stored = await sysDb.CompanyInvitations.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(i => i.Id == invitation.InvitationId);
            Assert.NotEqual(invitation.InvitationCode, stored.CodeHash);
            Assert.Equal(64, stored.CodeHash.Length);
            Assert.Null(stored.ConsumedAtUtc);
        }

        // Email mismatch does NOT consume invitation
        using var anonClient = factory.CreateClient();
        var wrongEmailRegister = await anonClient.PostAsJsonAsync("/api/auth/register", new
        {
            name = "Wrong Person",
            email = "attacker@evil.example",
            password = "Password123!",
            invitationCode = invitation.InvitationCode
        });
        Assert.Equal(HttpStatusCode.BadRequest, wrongEmailRegister.StatusCode);

        // Valid employee joins the exact company with exact invited permission
        var employeeRegister = await anonClient.PostAsJsonAsync("/api/auth/register", new
        {
            name = "Evan Worker",
            email = "EVAN.WORKER@BEACON.EXAMPLE",
            password = "EmployeePass123!",
            invitationCode = invitation.InvitationCode
        });
        Assert.Equal(HttpStatusCode.Created, employeeRegister.StatusCode);
        var employeeAuth = await employeeRegister.Content.ReadFromJsonAsync<AuthResponse>(JsonOptions);
        Assert.NotNull(employeeAuth);
        Assert.Equal(company.Company.Id, employeeAuth.User.CompanyId);
        Assert.Equal("Beacon Systems", employeeAuth.User.CompanyName);
        Assert.Equal([AppPermissions.Employee], employeeAuth.User.Permissions);

        // Single-use: subsequent attempt returns 409 Conflict
        var reuseResp = await anonClient.PostAsJsonAsync("/api/auth/register", new
        {
            name = "Evan Second",
            email = "evan.worker@beacon.example",
            password = "EmployeePass123!",
            invitationCode = invitation.InvitationCode
        });
        Assert.Equal(HttpStatusCode.Conflict, reuseResp.StatusCode);

        // Employee CANNOT create invitations -> 403 Forbidden
        using var employeeClient = factory.CreateBearerClient(employeeAuth.AccessToken);
        var employeeInviteResp = await employeeClient.PostAsJsonAsync("/api/companies/invitations", new
        {
            email = "someone@beacon.example",
            permission = "Employee"
        });
        Assert.Equal(HttpStatusCode.Forbidden, employeeInviteResp.StatusCode);

        // Invite an Approver and verify Approver ALSO cannot create invitations (only CompanyAdmin can)
        var approverInviteResp = await adminClient.PostAsJsonAsync("/api/companies/invitations", new
        {
            email = "alice.approver@beacon.example",
            permission = "Approver"
        });
        Assert.Equal(HttpStatusCode.Created, approverInviteResp.StatusCode);
        var approverInvite = await approverInviteResp.Content.ReadFromJsonAsync<CreateInvitationResponse>(JsonOptions);

        var approverRegResp = await anonClient.PostAsJsonAsync("/api/auth/register", new
        {
            name = "Alice Approver",
            email = "alice.approver@beacon.example",
            password = "ApproverPass123!",
            invitationCode = approverInvite!.InvitationCode
        });
        Assert.Equal(HttpStatusCode.Created, approverRegResp.StatusCode);
        var approverAuth = await approverRegResp.Content.ReadFromJsonAsync<AuthResponse>(JsonOptions);
        Assert.Equal([AppPermissions.Approver], approverAuth!.User.Permissions);

        using var approverClient = factory.CreateBearerClient(approverAuth.AccessToken);
        var approverInviteAttempt = await approverClient.PostAsJsonAsync("/api/companies/invitations", new
        {
            email = "another@beacon.example",
            permission = "Employee"
        });
        Assert.Equal(HttpStatusCode.Forbidden, approverInviteAttempt.StatusCode);

        // Anonymous cannot create invitations -> 401
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anonClient.PostAsJsonAsync("/api/companies/invitations", new
            {
                email = "x@beacon.example",
                permission = "Employee"
            })).StatusCode);
    }

    [Fact]
    public async Task RegisterWithInvitation_ExpiredInvitation_IsRejectedAndRemainsUnconsumed()
    {
        await using var factory = TeamExpenseApiFactory.Create(disableOutboxWorker: true);
        await factory.InitializeAsync();

        var company = await RegisterCompanyHelperAsync(
            factory, "Expiry Corp", "Ex Admin", "ex@expiry.example", "Password123!");
        using var adminClient = factory.CreateBearerClient(company.AccessToken);

        var inviteResp = await adminClient.PostAsJsonAsync("/api/companies/invitations", new
        {
            email = "late@expiry.example",
            permission = "Employee"
        });
        Assert.Equal(HttpStatusCode.Created, inviteResp.StatusCode);
        var invite = await inviteResp.Content.ReadFromJsonAsync<CreateInvitationResponse>(JsonOptions);

        await using (var sysDb = factory.CreateSystemDbContext())
        {
            await sysDb.CompanyInvitations.IgnoreQueryFilters()
                .Where(i => i.Id == invite!.InvitationId)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.ExpiresAtUtc, DateTime.UtcNow.AddMinutes(-1)));
        }

        using var anonClient = factory.CreateClient();
        var regResp = await anonClient.PostAsJsonAsync("/api/auth/register", new
        {
            name = "Too Late",
            email = "late@expiry.example",
            password = "Password123!",
            invitationCode = invite!.InvitationCode
        });

        Assert.Equal(HttpStatusCode.BadRequest, regResp.StatusCode);
        var problem = await regResp.Content.ReadFromJsonAsync<ProblemDetails>(JsonOptions);
        Assert.Contains("expired", problem?.Detail, StringComparison.OrdinalIgnoreCase);

        await using var sysDbCheck = factory.CreateSystemDbContext();
        Assert.False(await sysDbCheck.Users.IgnoreQueryFilters().AnyAsync(u => u.Email == "late@expiry.example"));
        var storedInvite = await sysDbCheck.CompanyInvitations.IgnoreQueryFilters().SingleAsync(i => i.Id == invite.InvitationId);
        Assert.Null(storedInvite.ConsumedAtUtc);
    }

    [Fact]
    public async Task RegisterWithInvitation_ConcurrentReuseAttempts_AllowExactlyOneSuccess()
    {
        await using var factory = TeamExpenseApiFactory.Create(
            disableOutboxWorker: true,
            configOverrides: new Dictionary<string, string?>
            {
                ["RateLimiting:RegistrationPermitLimit"] = "100"
            });
        await factory.InitializeAsync();

        var company = await RegisterCompanyHelperAsync(
            factory, "Concurrency Co", "Con Admin", "con@concurrency.example", "Password123!");
        using var adminClient = factory.CreateBearerClient(company.AccessToken);

        var inviteResp = await adminClient.PostAsJsonAsync("/api/companies/invitations", new
        {
            email = "racer@concurrency.example",
            permission = "Employee"
        });
        Assert.Equal(HttpStatusCode.Created, inviteResp.StatusCode);
        var invite = await inviteResp.Content.ReadFromJsonAsync<CreateInvitationResponse>(JsonOptions);

        var tasks = Enumerable.Range(0, 8).Select(async idx =>
        {
            using var client = factory.CreateClient();
            return await client.PostAsJsonAsync("/api/auth/register", new
            {
                name = $"Racer {idx}",
                email = "racer@concurrency.example",
                password = "Password123!",
                invitationCode = invite!.InvitationCode
            });
        });

        var responses = await Task.WhenAll(tasks);

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Created);
        Assert.Equal(7, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));

        await using var sysDb = factory.CreateSystemDbContext();
        Assert.Equal(1, await sysDb.Users.IgnoreQueryFilters().CountAsync(u => u.Email == "racer@concurrency.example"));
        var stored = await sysDb.CompanyInvitations.IgnoreQueryFilters().SingleAsync(i => i.Id == invite!.InvitationId);
        Assert.NotNull(stored.ConsumedAtUtc);
        Assert.NotNull(stored.ConsumedByUserId);
    }

    [Fact]
    public async Task PermissionEscalationAndCrossCompanySpoofing_ArePreventedAcrossEndpoints()
    {
        await using var factory = TeamExpenseApiFactory.Create(disableOutboxWorker: true);
        await factory.InitializeAsync();

        var companyA = await RegisterCompanyHelperAsync(factory, "Company A", "Admin A", "admina@a.example", "Password123!");
        var companyB = await RegisterCompanyHelperAsync(factory, "Company B", "Admin B", "adminb@b.example", "Password123!");

        using var adminAClient = factory.CreateBearerClient(companyA.AccessToken);

        // CompanyAdmin cannot create an invitation with CompanyAdmin or arbitrary permission
        var escalateInvite = await adminAClient.PostAsJsonAsync("/api/companies/invitations", new
        {
            email = "escalate@a.example",
            permission = "CompanyAdmin",
            companyId = companyB.Company.Id
        });
        Assert.Equal(HttpStatusCode.BadRequest, escalateInvite.StatusCode);

        // Even if request body specifies foreign companyId, server uses authenticated CompanyId
        var validInviteResp = await adminAClient.PostAsJsonAsync("/api/companies/invitations", new
        {
            email = "emp@a.example",
            permission = "Employee",
            companyId = companyB.Company.Id
        });
        Assert.Equal(HttpStatusCode.Created, validInviteResp.StatusCode);
        var validInvite = await validInviteResp.Content.ReadFromJsonAsync<CreateInvitationResponse>(JsonOptions);
        Assert.Equal(companyA.Company.Id, validInvite!.CompanyId);

        // Forged companyId, role, and permissions during user registration are ignored
        using var anonClient = factory.CreateClient();
        var forgedPayload = $$"""
        {
          "name": "Normal Employee",
          "email": "emp@a.example",
          "password": "Password123!",
          "invitationCode": "{{validInvite.InvitationCode}}",
          "companyId": "{{companyB.Company.Id}}",
          "role": "CompanyAdmin",
          "permission": "CompanyAdmin",
          "permissions": ["CompanyAdmin", "Approver"]
        }
        """;
        using var content = new StringContent(forgedPayload, Encoding.UTF8, "application/json");
        var regResp = await anonClient.PostAsync("/api/auth/register", content);
        Assert.Equal(HttpStatusCode.Created, regResp.StatusCode);
        var empAuth = await regResp.Content.ReadFromJsonAsync<AuthResponse>(JsonOptions);

        Assert.Equal(companyA.Company.Id, empAuth!.User.CompanyId);
        Assert.Equal(AppPermissions.Employee, empAuth.User.Role);
        Assert.Equal([AppPermissions.Employee], empAuth.User.Permissions);

        // Forged headers cannot escalate privileges or switch tenant
        using var spoofedEmp = factory.CreateBearerClient(empAuth.AccessToken);
        spoofedEmp.DefaultRequestHeaders.Add("X-Company-Id", companyB.Company.Id.ToString());
        spoofedEmp.DefaultRequestHeaders.Add("X-Role", "CompanyAdmin");
        spoofedEmp.DefaultRequestHeaders.Add("X-Permissions", "CompanyAdmin,Approver");

        var me = await spoofedEmp.GetFromJsonAsync<CurrentUserResponse>("/api/auth/me", JsonOptions);
        Assert.Equal(companyA.Company.Id, me!.CompanyId);
        Assert.Equal([AppPermissions.Employee], me.Permissions);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await spoofedEmp.PostAsJsonAsync("/api/companies/invitations", new { email = "x@a.example", permission = "Employee" })).StatusCode);
    }

    [Fact]
    public async Task DynamicCompanies_IsolateExpensesCachesDuplicatesSelfApprovalOutboxAndWebhooks()
    {
        await using var factory = TeamExpenseApiFactory.Create(disableOutboxWorker: true);
        await factory.InitializeAsync();

        var companyA = await RegisterCompanyHelperAsync(factory, "Dynamic A", "Admin A", "adma@dyn.example", "Password123!");
        var companyB = await RegisterCompanyHelperAsync(factory, "Dynamic B", "Admin B", "admb@dyn.example", "Password123!");

        var empA = await OnboardUserHelperAsync(factory, companyA.AccessToken, "Emp A", "empa@dyn.example", "Password123!", "Employee");
        var empB = await OnboardUserHelperAsync(factory, companyB.AccessToken, "Emp B", "empb@dyn.example", "Password123!", "Employee");

        using var adminAClient = factory.CreateBearerClient(companyA.AccessToken);
        using var adminBClient = factory.CreateBearerClient(companyB.AccessToken);
        using var empAClient = factory.CreateBearerClient(empA.AccessToken);
        using var empBClient = factory.CreateBearerClient(empB.AccessToken);

        // Submit expense in Company A
        var expAResp = await empAClient.PostAsJsonAsync("/api/expenses", new
        {
            amount = 145.50m,
            currency = "USD",
            expenseDate = "2026-12-10",
            description = "Cloud summit hotel stay",
            category = "Lodging"
        });
        Assert.Equal(HttpStatusCode.Created, expAResp.StatusCode);
        var expABody = await expAResp.Content.ReadFromJsonAsync<CreateExpenseResponse>(JsonOptions);
        Assert.Equal(companyA.Company.Id, expABody!.Expense.CompanyId);
        Assert.Empty(expABody.DuplicateWarnings);

        // Identical expense in Company B does NOT see Company A's duplicate warning
        var expBResp = await empBClient.PostAsJsonAsync("/api/expenses", new
        {
            amount = 145.50m,
            currency = "USD",
            expenseDate = "2026-12-10",
            description = "Cloud summit hotel stay",
            category = "Lodging"
        });
        Assert.Equal(HttpStatusCode.Created, expBResp.StatusCode);
        var expBBody = await expBResp.Content.ReadFromJsonAsync<CreateExpenseResponse>(JsonOptions);
        Assert.Equal(companyB.Company.Id, expBBody!.Expense.CompanyId);
        Assert.Empty(expBBody.DuplicateWarnings);

        // Cross-tenant GET/LIST/APPROVE/REJECT isolation between Dynamic A and Dynamic B
        Assert.Equal(HttpStatusCode.NotFound, (await empBClient.GetAsync($"/api/expenses/{expABody.Expense.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await adminBClient.PostAsync($"/api/expenses/{expABody.Expense.Id}/approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await adminBClient.PostAsync($"/api/expenses/{expABody.Expense.Id}/reject", null)).StatusCode);

        var listB = await empBClient.GetFromJsonAsync<PagedResponse<ExpenseResponse>>("/api/expenses", JsonOptions);
        Assert.Single(listB!.Items);
        Assert.All(listB.Items, item => Assert.Equal(companyB.Company.Id, item.CompanyId));

        // CompanyAdmin must NOT bypass self-approval or self-rejection restrictions
        var adminOwnExpenseResp = await adminAClient.PostAsJsonAsync("/api/expenses", new
        {
            amount = 50.00m,
            currency = "USD",
            expenseDate = "2026-12-11",
            description = "Admin travel taxi",
            category = "Travel"
        });
        Assert.Equal(HttpStatusCode.Created, adminOwnExpenseResp.StatusCode);
        var adminOwnExpense = await adminOwnExpenseResp.Content.ReadFromJsonAsync<CreateExpenseResponse>(JsonOptions);

        Assert.Equal(HttpStatusCode.Forbidden, (await adminAClient.PostAsync($"/api/expenses/{adminOwnExpense!.Expense.Id}/approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await adminAClient.PostAsync($"/api/expenses/{adminOwnExpense.Expense.Id}/reject", null)).StatusCode);

        // CompanyAdmin CAN approve employee expense in same company -> creates tenant-scoped OutboxMessage + invalidates cache
        var approveA = await adminAClient.PostAsync($"/api/expenses/{expABody.Expense.Id}/approve", null);
        Assert.Equal(HttpStatusCode.OK, approveA.StatusCode);

        // Re-approving is still rejected with 409 Conflict
        Assert.Equal(HttpStatusCode.Conflict, (await adminAClient.PostAsync($"/api/expenses/{expABody.Expense.Id}/approve", null)).StatusCode);

        // Approve B's expense with a distinct amount ($300.00) to verify monthly total cache isolation
        var expB2Resp = await empBClient.PostAsJsonAsync("/api/expenses", new
        {
            amount = 300.00m,
            currency = "USD",
            expenseDate = "2026-12-12",
            description = "Team hardware supplies",
            category = "Supplies"
        });
        var expB2 = await expB2Resp.Content.ReadFromJsonAsync<CreateExpenseResponse>(JsonOptions);
        Assert.Equal(HttpStatusCode.OK, (await adminBClient.PostAsync($"/api/expenses/{expB2!.Expense.Id}/approve", null)).StatusCode);

        var totalA = await empAClient.GetFromJsonAsync<MonthlyTotalResponse>("/api/expenses/monthly-total?year=2026&month=12", JsonOptions);
        var totalB = await empBClient.GetFromJsonAsync<MonthlyTotalResponse>("/api/expenses/monthly-total?year=2026&month=12", JsonOptions);

        Assert.Equal(companyA.Company.Id, totalA!.CompanyId);
        Assert.Equal(14550L, totalA.TotalMinorUnits);
        Assert.Equal(companyB.Company.Id, totalB!.CompanyId);
        Assert.Equal(30000L, totalB.TotalMinorUnits);

        var cache = factory.Services.GetRequiredService<IMemoryCache>();
        Assert.True(cache.TryGetValue(MonthlyTotalCache.BuildCacheKey(companyA.Company.Id, 2026, 12), out MonthlyTotalResponse? cachedA));
        Assert.True(cache.TryGetValue(MonthlyTotalCache.BuildCacheKey(companyB.Company.Id, 2026, 12), out MonthlyTotalResponse? cachedB));
        Assert.Equal(14550L, cachedA!.TotalMinorUnits);
        Assert.Equal(30000L, cachedB!.TotalMinorUnits);

        // Process outbox for dynamically provisioned Company A
        using (var scope = factory.Services.CreateScope())
        {
            var outboxProcessor = scope.ServiceProvider.GetRequiredService<IOutboxProcessor>();
            var processedCount = await outboxProcessor.ProcessPendingBatchAsync(CancellationToken.None);
            Assert.Equal(2, processedCount);
        }

        Assert.Contains(factory.CapturedLogs, line =>
            line.Contains("Notification sent", StringComparison.Ordinal) &&
            line.Contains(companyA.Company.Id.ToString(), StringComparison.OrdinalIgnoreCase));

        // Payment webhook still works strictly with X-Webhook-Secret and rejects JWT tokens
        using var jwtAsWebhookClient = factory.CreateClient();
        jwtAsWebhookClient.DefaultRequestHeaders.Add(WebhookOptions.SecretHeaderName, companyA.AccessToken);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await jwtAsWebhookClient.PostAsJsonAsync("/webhooks/payment", new { eventId = "evt-dyn-unauth" })).StatusCode);

        using var webhookClient = factory.CreateClient();
        webhookClient.DefaultRequestHeaders.Add(WebhookOptions.SecretHeaderName, TeamExpenseApiFactory.WebhookSecret);
        var wh1 = await (await webhookClient.PostAsJsonAsync("/webhooks/payment", new { eventId = "evt-dyn-1" })).Content.ReadFromJsonAsync<PaymentWebhookResponse>(JsonOptions);
        var wh2 = await (await webhookClient.PostAsJsonAsync("/webhooks/payment", new { eventId = "evt-dyn-1" })).Content.ReadFromJsonAsync<PaymentWebhookResponse>(JsonOptions);
        Assert.True(wh1!.Processed);
        Assert.False(wh2!.Processed);
    }

    [Fact]
    public async Task RateLimiting_Enforces429OnExcessiveRegistrationAndLoginAttempts()
    {
        await using var factory = TeamExpenseApiFactory.Create(
            disableOutboxWorker: true,
            configOverrides: new Dictionary<string, string?>
            {
                ["RateLimiting:RegistrationPermitLimit"] = "2",
                ["RateLimiting:RegistrationWindowSeconds"] = "60",
                ["RateLimiting:LoginPermitLimit"] = "2",
                ["RateLimiting:LoginWindowSeconds"] = "60"
            });
        await factory.InitializeAsync();

        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/companies/register", new
        {
            companyName = "Rate Co 1",
            adminName = "Rate 1",
            email = "r1@rate.example",
            password = "Password123!"
        })).StatusCode);

        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/companies/register", new
        {
            companyName = "Rate Co 2",
            adminName = "Rate 2",
            email = "r2@rate.example",
            password = "Password123!"
        })).StatusCode);

        var rateLimitedReg = await client.PostAsJsonAsync("/api/companies/register", new
        {
            companyName = "Rate Co 3",
            adminName = "Rate 3",
            email = "r3@rate.example",
            password = "Password123!"
        });
        Assert.Equal(HttpStatusCode.TooManyRequests, rateLimitedReg.StatusCode);
        Assert.Equal("application/problem+json", rateLimitedReg.Content.Headers.ContentType?.MediaType);

        // Login rate limit (limit = 2)
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/auth/login", new
            {
                email = "r1@rate.example",
                password = "WrongPassword!"
            })).StatusCode);
        }

        var rateLimitedLogin = await client.PostAsJsonAsync("/api/auth/login", new
        {
            email = "r1@rate.example",
            password = "WrongPassword!"
        });
        Assert.Equal(HttpStatusCode.TooManyRequests, rateLimitedLogin.StatusCode);
        Assert.Equal("application/problem+json", rateLimitedLogin.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task ProductionEnvironment_DisablesDemoCredentialsAndFailsClosedWithoutSigningKey()
    {
        await using var baseFactory = TeamExpenseApiFactory.Create(disableOutboxWorker: true);
        await baseFactory.InitializeAsync();

        // In Production with SigningKey set, DemoApiKey is rejected cleanly (401)
        await using (var prodFactory = baseFactory.WithWebHostBuilder(b => b.UseEnvironment("Production")))
        {
            using var demoClient = prodFactory.CreateClient();
            demoClient.DefaultRequestHeaders.Add(ApiKeyAuthenticationHandler.HeaderName, TeamExpenseApiFactory.AcmeEmployeeKey);
            Assert.Equal(HttpStatusCode.Unauthorized, (await demoClient.GetAsync("/api/expenses")).StatusCode);
        }

        // In Production WITHOUT Jwt:SigningKey configured, startup fails closed immediately
        await using var noKeyFactory = baseFactory.WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Production");
            b.ConfigureAppConfiguration((_, cfg) =>
            {
                cfg.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Jwt:SigningKey"] = ""
                });
            });
        });

        Assert.Throws<InvalidOperationException>(() => _ = noKeyFactory.Services);
    }

    private static async Task<RegisterCompanyResponse> RegisterCompanyHelperAsync(
        TeamExpenseApiFactory factory,
        string companyName,
        string adminName,
        string email,
        string password)
    {
        using var client = factory.CreateClient();
        var resp = await client.PostAsJsonAsync("/api/companies/register", new
        {
            companyName,
            adminName,
            email,
            password
        });
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        return (await resp.Content.ReadFromJsonAsync<RegisterCompanyResponse>(JsonOptions))!;
    }

    private static async Task<AuthResponse> OnboardUserHelperAsync(
        TeamExpenseApiFactory factory,
        string adminToken,
        string name,
        string email,
        string password,
        string permission)
    {
        using var adminClient = factory.CreateBearerClient(adminToken);
        var invResp = await adminClient.PostAsJsonAsync("/api/companies/invitations", new { email, permission });
        Assert.Equal(HttpStatusCode.Created, invResp.StatusCode);
        var invite = (await invResp.Content.ReadFromJsonAsync<CreateInvitationResponse>(JsonOptions))!;

        using var anonClient = factory.CreateClient();
        var regResp = await anonClient.PostAsJsonAsync("/api/auth/register", new
        {
            name,
            email,
            password,
            invitationCode = invite.InvitationCode
        });
        Assert.Equal(HttpStatusCode.Created, regResp.StatusCode);
        return (await regResp.Content.ReadFromJsonAsync<AuthResponse>(JsonOptions))!;
    }

    private static string CreateCustomJwt(
        JsonWebTokenHandler handler,
        SymmetricSecurityKey key,
        string issuer,
        string audience,
        DateTime expiresUtc,
        Guid userId,
        Guid companyId)
    {
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            NotBefore = expiresUtc.AddMinutes(-60),
            IssuedAt = expiresUtc.AddMinutes(-60),
            Expires = expiresUtc,
            Subject = new ClaimsIdentity(
            [
                new Claim(JwtRegisteredClaimNames.Sub, userId.ToString()),
                new Claim(HttpTenantContext.UserIdClaimType, userId.ToString()),
                new Claim(HttpTenantContext.CompanyIdClaimType, companyId.ToString()),
                new Claim(HttpTenantContext.PermissionClaimType, AppPermissions.CompanyAdmin)
            ]),
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256)
        };

        return handler.CreateToken(descriptor);
    }

    private sealed class FailUserInsertInterceptor : DbCommandInterceptor
    {
        private int _armed;

        public string DatabasePath { get; set; } = string.Empty;
        public void ArmFailure() => Interlocked.Exchange(ref _armed, 1);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (_armed == 1 &&
                command.CommandText.Contains("INSERT INTO \"Users\"", StringComparison.OrdinalIgnoreCase) &&
                Interlocked.Exchange(ref _armed, 0) == 1)
            {
                throw new InvalidOperationException("Simulated Users persistence failure.");
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
