using System.Security.Claims;
using System.Text.Json;
using IdentityService.Controllers;
using IdentityService.Data;
using IdentityService.Models;
using IdentityService.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SharedKernel.Events;
using SharedKernel.Events.EventContracts;
using SharedKernel.Extensions;
using SharedKernel.Messaging;

namespace IdentityService.Tests;

public class AdminRbacTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly IdentityDbContext _context;
    private readonly PasswordHasher _hasher = new();

    public AdminRbacTests()
    {
        _connection = new SqliteConnection("Filename=:memory:");
        _connection.Open();
        var opts = new DbContextOptionsBuilder<IdentityDbContext>().UseSqlite(_connection).Options;
        _context = new IdentityDbContext(opts);
    }

    [Fact]
    public async Task Test_D66_AD04_AdminSeedAndLockedLoginReturns403AccountDisabled()
    {
        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Seed:Admin:Email"] = "seedadmin@qa.local",
                ["Seed:Admin:Password"] = "QaAdmin@12345"
            })
            .Build();

        await DbInitializer.InitializeAsync(_context, NullLogger.Instance, cfg, _hasher);

        var admin = await _context.Users.Include(u => u.UserRoles).ThenInclude(ur => ur.Role)
            .FirstOrDefaultAsync(u => u.Email == "seedadmin@qa.local");
        Assert.NotNull(admin);
        Assert.Equal(UserStatus.Active, admin.Status);
        Assert.Contains(admin.UserRoles, ur => ur.Role.Name == "Admin");

        // Lock a normal user and verify login contract D64 (403 ACCOUNT_DISABLED on valid pass, 401 on wrong pass)
        var user = new User
        {
            Id = Guid.NewGuid(),
            Email = "locked@qa.local",
            PasswordHash = _hasher.HashPassword("RightPass@123"),
            Status = UserStatus.Locked
        };
        user.UserRoles.Add(new UserRole { UserId = user.Id, RoleId = 2 });
        _context.Users.Add(user);
        await _context.SaveChangesAsync();

        var tokenService = new TokenService(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:SigningKey"] = "SuperSecretUnitTestKeyAtLeast32BytesLong!"
        }).Build());

        var authCtrl = new AuthController(_context, _hasher, tokenService, NullLogger<AuthController>.Instance);

        var validRes = Assert.IsType<ObjectResult>(await authCtrl.Login(new DTOs.LoginRequest { Email = "locked@qa.local", Password = "RightPass@123" }));
        Assert.Equal(403, validRes.StatusCode);
        Assert.Contains("ACCOUNT_DISABLED", JsonSerializer.Serialize(validRes.Value));

        var wrongRes = await authCtrl.Login(new DTOs.LoginRequest { Email = "locked@qa.local", Password = "Wrong" });
        Assert.IsType<UnauthorizedObjectResult>(wrongRes);
    }

    [Fact]
    public async Task Test_AD06_RB03_RB04_CannotLockSelfOrLastAdminAndRejectsUnknownRole()
    {
        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Seed:Admin:Email"] = "onlyadmin@qa.local",
                ["Seed:Admin:Password"] = "QaAdmin@12345"
            })
            .Build();
        await DbInitializer.InitializeAsync(_context, NullLogger.Instance, cfg, _hasher);
        var admin = await _context.Users.FirstAsync(u => u.Email == "onlyadmin@qa.local");

        var rev = new FakeRevocationStore();
        var ctrl = new AdminUsersController(_context, rev, NullLogger<AdminUsersController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([
                        new Claim(ClaimTypes.NameIdentifier, admin.Id.ToString()),
                        new Claim(ClaimTypes.Role, "Admin")
                    ], "test"))
                }
            }
        };

        var selfLock = Assert.IsType<ConflictObjectResult>(await ctrl.LockUser(admin.Id, new LockUserRequest("test")));
        Assert.Contains("CANNOT_LOCK_SELF", JsonSerializer.Serialize(selfLock.Value));

        // Another admin tries to lock the only real admin
        ctrl.ControllerContext.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
            new Claim(ClaimTypes.Role, "Admin")
        ], "test"));
        var lastAdminLock = Assert.IsType<ConflictObjectResult>(await ctrl.LockUser(admin.Id, new LockUserRequest("test")));
        Assert.Contains("LAST_ADMIN", JsonSerializer.Serialize(lastAdminLock.Value));

        var lastAdminRole = Assert.IsType<ConflictObjectResult>(await ctrl.UpdateUserRoles(admin.Id, new UpdateUserRolesRequest(["User"])));
        Assert.Contains("LAST_ADMIN", JsonSerializer.Serialize(lastAdminRole.Value));

        var invalidRole = await ctrl.UpdateUserRoles(admin.Id, new UpdateUserRolesRequest(["Root"]));
        Assert.IsType<BadRequestObjectResult>(invalidRole);
    }

    [Fact]
    public async Task Test_RB06_InternalEndpoints_RequireSystemOnlyPolicy_ClosingB5A2()
    {
        await Task.CompletedTask;
        var controllersAndActions = new (Type Ctrl, string Method)[]
        {
            (typeof(global::CategoryService.Controllers.CategoriesController), "GetInternalCategory"),
            (typeof(global::WalletService.Controllers.WalletsController), "GetInternalWallet"),
            (typeof(global::UserProfileService.Controllers.ExchangeRatesController), "GetInternalExchangeRate"),
            (typeof(global::FileService.Controllers.FilesController), "GetInternalFileMetadata"),
            (typeof(global::TransactionService.Controllers.InternalTransactionsController), "GetAllTransactions")
        };

        foreach (var (ctrl, methodName) in controllersAndActions)
        {
            var attrs = ctrl.GetCustomAttributes(typeof(AuthorizeAttribute), true)
                .Concat(ctrl.GetMethod(methodName)!.GetCustomAttributes(typeof(AuthorizeAttribute), true))
                .Cast<AuthorizeAttribute>()
                .ToList();
            Assert.Contains(attrs, a => a.Policy == "SystemOnly");
        }
    }

    [Fact]
    public async Task Test_RB08_PermissionsMatrixAndPolicyChecks()
    {
        await DbInitializer.InitializeAsync(_context, NullLogger.Instance);
        var supportRole = await _context.Roles.Include(r => r.RolePermissions).ThenInclude(rp => rp.Permission)
            .FirstAsync(r => r.Name == "Support");
        var supportPerms = supportRole.RolePermissions.Select(rp => rp.Permission.Code).ToHashSet();

        Assert.Equal(new HashSet<string> { AppPermissions.UsersRead, AppPermissions.AuditRead }, supportPerms);

        // Verify policy evaluation per D65
        var supportPrincipal = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("role", "Support"),
            new Claim("perm", AppPermissions.UsersRead),
            new Claim("perm", AppPermissions.AuditRead)
        ], "jwt"));
        Assert.True(JwtAuthExtensions.HasPermission(supportPrincipal, AppPermissions.UsersRead));
        Assert.False(JwtAuthExtensions.HasPermission(supportPrincipal, AppPermissions.UsersLock));

        var adminPrincipal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("role", "Admin")], "jwt"));
        Assert.All(AppPermissions.All, p => Assert.True(JwtAuthExtensions.HasPermission(adminPrincipal, p)));

        // Verify exact policy attributes on admin controllers
        var usersAttr = typeof(AdminUsersController).GetMethod("GetUsers")!
            .GetCustomAttributes(typeof(AuthorizeAttribute), false).Cast<AuthorizeAttribute>().Single();
        Assert.Equal(AppPermissions.UsersRead, usersAttr.Policy);

        var lockAttr = typeof(AdminUsersController).GetMethod("LockUser")!
            .GetCustomAttributes(typeof(AuthorizeAttribute), false).Cast<AuthorizeAttribute>().Single();
        Assert.Equal(AppPermissions.UsersLock, lockAttr.Policy);

        var rolesWriteAttr = typeof(AdminUsersController).GetMethod("UpdateUserRoles")!
            .GetCustomAttributes(typeof(AuthorizeAttribute), false).Cast<AuthorizeAttribute>().Single();
        Assert.Equal(AppPermissions.UsersRolesWrite, rolesWriteAttr.Policy);

        var ratesAttr = typeof(global::UserProfileService.Controllers.ExchangeRatesController).GetMethod("UpdateExchangeRate")!
            .GetCustomAttributes(typeof(AuthorizeAttribute), false).Cast<AuthorizeAttribute>().Single();
        Assert.Equal(AppPermissions.RatesWrite, ratesAttr.Policy);

        var catDefAttr = typeof(global::CategoryService.Controllers.CategoryDefaultsController)
            .GetCustomAttributes(typeof(AuthorizeAttribute), false).Cast<AuthorizeAttribute>().Single();
        Assert.Equal(AppPermissions.CategoriesDefaultsWrite, catDefAttr.Policy);
    }

    [Fact]
    public void Test_EM02_IdentityService_HasNoSmtpClientOrChannel()
    {
        var assembly = typeof(AuthController).Assembly;
        var loggingSenderType = assembly.GetType("IdentityService.Services.LoggingEmailSender");
        var emailBgType = assembly.GetType("IdentityService.Services.EmailDispatchBackgroundService");
        Assert.Null(loggingSenderType);
        Assert.Null(emailBgType);

        var ctorParams = typeof(AuthController).GetConstructors()[0].GetParameters();
        Assert.DoesNotContain(ctorParams, p => p.ParameterType.Name.Contains("EmailSender", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Test_D67_N44_RegisterPublishFailsLogsError_ThenResendConfirmationDeliversEmail()
    {
        await DbInitializer.InitializeAsync(_context, NullLogger.Instance);

        var publisher = new ToggleableEventPublisher { ShouldThrow = true };
        var captureLogger = new CapturingLogger<AuthController>();
        var clock = new FakeClock(new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero));
        var limiter = new InMemoryResendConfirmationRateLimiter();
        var tokenService = new TokenService(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:SigningKey"] = "SuperSecretUnitTestKeyAtLeast32BytesLong!"
        }).Build());

        var ctrl = new AuthController(_context, _hasher, tokenService, captureLogger, publisher, null, clock, limiter);

        // 1. Register while broker is down -> 201 (X04), logs Error, PendingConfirm user created
        var regResult = Assert.IsType<ObjectResult>(await ctrl.Register(new DTOs.RegisterRequest
        {
            Email = "n44user@qa.local",
            Password = "Password@123",
            ConfirmPassword = "Password@123",
            FullName = "N44 User"
        }));
        Assert.Equal(201, regResult.StatusCode);
        Assert.Contains(captureLogger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("EmailRequestedEvent"));
        Assert.Empty(publisher.PublishedEvents);

        var firstToken = await _context.UserTokens.SingleAsync();
        Assert.Null(firstToken.UsedAt);

        // 2. D72 Outbox: Resend via OutboxEventPublisher succeeds (200) even when RabbitMQ raw broker is down,
        //    commits new UserToken + OutboxMessage atomically, and OutboxDispatcher delivers EmailRequestedEvent once broker recovers
        var rawBroker = new FakeRawPublisher { ShouldThrow = true };
        using var sp = new ServiceCollection()
            .AddSingleton(_context)
            .BuildServiceProvider();
        var wakeSignal = new OutboxWakeSignal();
        var outboxPublisher = new OutboxEventPublisher<IdentityDbContext>(_context, wakeSignal);
        var dispatcher = new OutboxDispatcher<IdentityDbContext>(sp, rawBroker, wakeSignal, NullLogger<OutboxDispatcher<IdentityDbContext>>.Instance);
        var outboxCtrl = new AuthController(_context, _hasher, tokenService, captureLogger, outboxPublisher, null, clock, limiter);

        var okResend1 = Assert.IsType<OkObjectResult>(await outboxCtrl.ResendConfirmation(new DTOs.ResendConfirmationRequest { Email = "n44user@qa.local" }));
        Assert.Equal(200, okResend1.StatusCode);

        var oldTokenReloaded = await _context.UserTokens.FirstAsync(t => t.Id == firstToken.Id);
        Assert.NotNull(oldTokenReloaded.UsedAt);
        Assert.Equal(2, await _context.UserTokens.CountAsync());
        var outboxPending = await _context.OutboxMessages.SingleAsync();
        Assert.Null(outboxPending.SentAt);

        // Broker still down -> dispatcher retains message and increments Attempts
        Assert.Equal(0, await dispatcher.ProcessPendingAsync());
        var failedMsg = await _context.OutboxMessages.SingleAsync();
        Assert.Null(failedMsg.SentAt);
        Assert.Equal(1, failedMsg.Attempts);

        // 3. Broker recovers -> dispatcher delivers queued EmailRequestedEvent and marks SentAt
        rawBroker.ShouldThrow = false;
        Assert.Equal(1, await dispatcher.ProcessPendingAsync());
        var emailRaw = Assert.Single(rawBroker.Published);
        Assert.Equal("identity.email_requested", emailRaw.RoutingKey);
        Assert.Contains("n44user@qa.local", emailRaw.Payload);
        Assert.Contains("/confirm-email?token=", emailRaw.Payload);
        Assert.NotNull((await _context.OutboxMessages.SingleAsync()).SentAt);

        // 4. Rate limit: calling again within 60s returns same 200 message without enqueueing a duplicate outbox event
        clock.Advance(TimeSpan.FromSeconds(30));
        var throttled = Assert.IsType<OkObjectResult>(await outboxCtrl.ResendConfirmation(new DTOs.ResendConfirmationRequest { Email = "n44user@qa.local" }));
        Assert.Equal(JsonSerializer.Serialize(okResend1.Value), JsonSerializer.Serialize(throttled.Value));
        Assert.Single(await _context.OutboxMessages.ToListAsync());

        // 5. After 60s -> allowed again
        clock.Advance(TimeSpan.FromSeconds(31));
        var okResend2 = Assert.IsType<OkObjectResult>(await outboxCtrl.ResendConfirmation(new DTOs.ResendConfirmationRequest { Email = "n44user@qa.local" }));
        Assert.Equal(2, await _context.OutboxMessages.CountAsync());

        // 6. Unknown email -> identical 200 body (no enumeration)
        var unknown = Assert.IsType<OkObjectResult>(await outboxCtrl.ResendConfirmation(new DTOs.ResendConfirmationRequest { Email = "missing@qa.local" }));
        Assert.Equal(JsonSerializer.Serialize(okResend1.Value), JsonSerializer.Serialize(unknown.Value));
    }

    private sealed class FakeRawPublisher : IRawEventPublisher
    {
        public bool ShouldThrow { get; set; }
        public List<(Guid EventId, string EventType, string RoutingKey, string Payload)> Published { get; } = new();
        public Task PublishRawAsync(Guid eventId, string eventType, string routingKey, string payloadJson, string? correlationId = null, DateTime? occurredAtUtc = null, CancellationToken cancellationToken = default)
        {
            if (ShouldThrow) throw new InvalidOperationException("Simulated RabbitMQ down");
            Published.Add((eventId, eventType, routingKey, payloadJson));
            return Task.CompletedTask;
        }
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    private sealed class FakeRevocationStore : ISessionRevocationStore
    {
        public bool ThrowOnWrite { get; set; }
        public Task SetLockedAsync(Guid userId, CancellationToken cancellationToken = default)
            => ThrowOnWrite ? throw new InvalidOperationException("Simulated Redis write failure after commit") : Task.CompletedTask;
        public Task ClearLockedAsync(Guid userId, CancellationToken cancellationToken = default)
            => ThrowOnWrite ? throw new InvalidOperationException("Simulated Redis write failure after commit") : Task.CompletedTask;
        public Task SetValidAfterNowAsync(Guid userId, CancellationToken cancellationToken = default)
            => ThrowOnWrite ? throw new InvalidOperationException("Simulated Redis write failure after commit") : Task.CompletedTask;
    }

    [Fact]
    public async Task Test_N57_AdminLockUser_RedisThrowsAfterCommit_OutboxUserLockedStillPersisted()
    {
        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Seed:Admin:Email"] = "n57admin@qa.local",
                ["Seed:Admin:Password"] = "QaAdmin@12345"
            })
            .Build();
        await DbInitializer.InitializeAsync(_context, NullLogger.Instance, cfg, _hasher);

        var admin = await _context.Users.FirstAsync(u => u.Email == "n57admin@qa.local");
        var target = new User
        {
            Id = Guid.NewGuid(),
            Email = "n57victim@qa.local",
            PasswordHash = _hasher.HashPassword("Pass@12345"),
            Status = UserStatus.Active
        };
        target.UserRoles.Add(new UserRole { UserId = target.Id, RoleId = 2 });
        _context.Users.Add(target);
        await _context.SaveChangesAsync();

        var rev = new FakeRevocationStore { ThrowOnWrite = true };
        var outboxPublisher = new OutboxEventPublisher<IdentityDbContext>(_context);
        var ctrl = new AdminUsersController(_context, rev, NullLogger<AdminUsersController>.Instance, outboxPublisher)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([
                        new Claim(ClaimTypes.NameIdentifier, admin.Id.ToString()),
                        new Claim(ClaimTypes.Role, "Admin")
                    ], "test"))
                }
            }
        };

        // 1. Redis ném lỗi SAU khi DB + Outbox đã commit -> Outbox UserLocked vẫn tồn tại
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ctrl.LockUser(target.Id, new LockUserRequest("Vi phạm D72/N57")));

        _context.ChangeTracker.Clear();
        var reloaded = await _context.Users.AsNoTracking().FirstAsync(u => u.Id == target.Id);
        Assert.Equal(UserStatus.Locked, reloaded.Status);
        var outboxMsg = await _context.OutboxMessages.SingleAsync();
        Assert.Equal("identity.user_locked", outboxMsg.RoutingKey);
        Assert.Equal("UserLockedEvent", outboxMsg.Type);
        Assert.Null(outboxMsg.SentAt);

        // 2. Nếu publisher ném lỗi trước commit -> rollback sạch User (không lưu half-state)
        var target2 = new User
        {
            Id = Guid.NewGuid(),
            Email = "n57rollback@qa.local",
            PasswordHash = _hasher.HashPassword("Pass@12345"),
            Status = UserStatus.Active
        };
        _context.Users.Add(target2);
        await _context.SaveChangesAsync();

        var failCtrl = new AdminUsersController(
            _context,
            new FakeRevocationStore(),
            NullLogger<AdminUsersController>.Instance,
            new ToggleableEventPublisher { ShouldThrow = true })
        {
            ControllerContext = ctrl.ControllerContext
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            failCtrl.LockUser(target2.Id, new LockUserRequest("Rollback test")));

        _context.ChangeTracker.Clear();
        var rolledBack = await _context.Users.AsNoTracking().FirstAsync(u => u.Id == target2.Id);
        Assert.Equal(UserStatus.Active, rolledBack.Status);
    }

    private sealed class ToggleableEventPublisher : IEventPublisher
    {
        public bool ShouldThrow { get; set; }
        public List<IntegrationEvent> PublishedEvents { get; } = new();
        public Task PublishAsync<TEvent>(TEvent @event, string routingKey, CancellationToken cancellationToken = default)
            where TEvent : IntegrationEvent
        {
            if (ShouldThrow) throw new InvalidOperationException("RabbitMQ down");
            PublishedEvents.Add(@event);
            return Task.CompletedTask;
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed class FakeClock : TimeProvider
    {
        private DateTimeOffset _now;
        public FakeClock(DateTimeOffset initial) => _now = initial;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan ts) => _now = _now.Add(ts);
    }
}

