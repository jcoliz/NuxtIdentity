using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NuxtIdentity.AspNetCore.Configuration;
using NuxtIdentity.Core.Abstractions;
using NuxtIdentity.Core.Models;

namespace NuxtIdentity.AspNetCore.Services;

/// <summary>
/// Applies configured Identity and invitation seed data without modifying existing records.
/// </summary>
/// <typeparam name="TUser">The application's Identity user type.</typeparam>
public sealed partial class IdentitySeeder<TUser>
    where TUser : IdentityUser
{
    private const string SectionName = "IdentitySeeder";

    private readonly IConfiguration _configuration;
    private readonly UserManager<TUser> _userManager;
    private readonly RoleManager<IdentityRole> _roleManager;
    private readonly IInvitationService? _invitationService;
    private readonly IReadOnlyList<ISeedStage> _stages;
    private readonly ILogger<IdentitySeeder<TUser>> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="IdentitySeeder{TUser}"/> class.
    /// </summary>
    public IdentitySeeder(
        IConfiguration configuration,
        UserManager<TUser> userManager,
        RoleManager<IdentityRole> roleManager,
        IServiceProvider serviceProvider,
        IEnumerable<ISeedStage> stages,
        ILogger<IdentitySeeder<TUser>> logger)
    {
        _configuration = configuration;
        _userManager = userManager;
        _roleManager = roleManager;
        _invitationService = serviceProvider.GetService<IInvitationService>();
        _stages = stages
            .OrderBy(stage => stage.Order)
            .ThenBy(stage => stage.Name ?? string.Empty, StringComparer.Ordinal)
            .ToList();
        _logger = logger;
    }

    /// <summary>
    /// Seeds configured groups in deterministic order.
    /// </summary>
    public async Task SeedAsync(CancellationToken cancellationToken = default)
    {
        var summary = new SeedSummary();
        var groups = ReadGroups(_configuration.GetSection(SectionName))
            .OrderBy(group => group.Options.Order)
            .ThenBy(group => group.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (_invitationService is null)
        {
            var invitationCount = groups.Sum(group => group.Options.Invitations.Count);
            if (invitationCount > 0)
            {
                LogInvitationServiceNotRegistered(invitationCount);
            }
        }

        foreach (var group in groups)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (group.Options.ConfigurationError is not null)
            {
                RecordConfigurationFailure(summary, group.Name, group.Path, "group",
                    group.Options.ConfigurationError);
            }

            await SeedRolesAsync(group, summary, cancellationToken);
            await SeedUsersAsync(group, summary, cancellationToken);
            await SeedUserRolesAsync(group, summary, cancellationToken);
            await SeedUserClaimsAsync(group, summary, cancellationToken);
            await SeedRoleClaimsAsync(group, summary, cancellationToken);
            await SeedInvitationsAsync(group, _invitationService, summary, cancellationToken);
            await SeedCustomStagesAsync(group, summary, cancellationToken);
        }

        if (summary.Failed == 0 && summary.Skipped == summary.AlreadyExisting)
        {
            LogSeedingCompleted(summary.Succeeded, summary.Failed, summary.Skipped);
        }
        else
        {
            LogSeedingPartiallyCompleted(summary.Succeeded, summary.Failed, summary.Skipped);
        }
    }

    private async Task SeedRolesAsync(
        SeedGroup group,
        SeedSummary summary,
        CancellationToken cancellationToken)
    {
        foreach (var options in group.Options.Roles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = options.ConfigurationPath ?? group.Path;
            await RunOperationAsync(group.Name, path, "role", SafeKey(options.Name), summary, cancellationToken, async () =>
            {
                if (options.ConfigurationError is not null)
                    return SeedResult.Failure(options.ConfigurationError);

                if (string.IsNullOrWhiteSpace(options.Name))
                    return SeedResult.Failure("Role name is required.");

                string? id = null;
                if (!string.IsNullOrWhiteSpace(options.Id))
                {
                    if (!Guid.TryParse(options.Id, out var roleId))
                        return SeedResult.Failure("Role ID must be a valid GUID.");
                    if (roleId == Guid.Empty)
                        return SeedResult.Failure("Role ID must not be an empty GUID. Replace the placeholder value.");

                    id = roleId.ToString("D");
                }

                var existingRole = await _roleManager.FindByNameAsync(options.Name);
                if (existingRole is not null)
                    return SeedResult.AlreadyExists("Role already exists.");

                var role = new IdentityRole(options.Name);
                if (id is not null)
                    role.Id = id;

                return IdentityResultToOutcome(await _roleManager.CreateAsync(role));
            });
        }
    }

    private async Task SeedUsersAsync(
        SeedGroup group,
        SeedSummary summary,
        CancellationToken cancellationToken)
    {
        foreach (var options in group.Options.Users)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = options.ConfigurationPath ?? group.Path;
            await RunOperationAsync(group.Name, path, "user", SafeKey(options.UserName), summary, cancellationToken, async () =>
            {
                if (options.ConfigurationError is not null)
                    return SeedResult.Failure(options.ConfigurationError);

                if (string.IsNullOrWhiteSpace(options.UserName))
                    return SeedResult.Failure("Username is required.");

                if (string.IsNullOrWhiteSpace(options.Password))
                    return SeedResult.Failure("Password is required.");

                if (await _userManager.FindByNameAsync(options.UserName) is not null)
                    return SeedResult.AlreadyExists("User already exists.");

                var user = Activator.CreateInstance<TUser>() ??
                    throw new InvalidOperationException("The configured Identity user type could not be instantiated.");
                user.UserName = options.UserName;
                user.Email = options.Email;
                user.EmailConfirmed = options.EmailConfirmed;

                var result = string.IsNullOrEmpty(options.Password)
                    ? await _userManager.CreateAsync(user)
                    : await _userManager.CreateAsync(user, options.Password);

                return IdentityResultToOutcome(result);
            });
        }
    }

    private async Task SeedUserRolesAsync(
        SeedGroup group,
        SeedSummary summary,
        CancellationToken cancellationToken)
    {
        foreach (var userOptions in group.Options.Users)
        {
            for (var roleIndex = 0; roleIndex < userOptions.Roles.Count; roleIndex++)
            {
                var roleName = userOptions.Roles[roleIndex];
                cancellationToken.ThrowIfCancellationRequested();
                var key = $"{SafeKey(userOptions.UserName)} -> {SafeKey(roleName)}";
                var path = roleIndex < userOptions.RoleConfigurationPaths.Count
                    ? userOptions.RoleConfigurationPaths[roleIndex]
                    : userOptions.ConfigurationPath is null
                        ? group.Path
                        : $"{userOptions.ConfigurationPath}:Roles:{roleIndex}";

                await RunOperationAsync(group.Name, path, "user role", key, summary, cancellationToken, async () =>
                {
                    if (string.IsNullOrWhiteSpace(userOptions.UserName))
                        return SeedResult.Failure("Username is required for role assignment.");

                    if (string.IsNullOrWhiteSpace(roleName))
                        return SeedResult.Failure("Role name is required for role assignment.");

                    var user = await _userManager.FindByNameAsync(userOptions.UserName);
                    var role = await _roleManager.FindByNameAsync(roleName);
                    if (user is null || role is null)
                        return SeedResult.Skipped("Required user or role is unavailable.");

                    var currentRoles = await _userManager.GetRolesAsync(user);
                    if (currentRoles.Contains(roleName, StringComparer.OrdinalIgnoreCase))
                        return SeedResult.AlreadyExists("User role assignment already exists.");

                    return IdentityResultToOutcome(await _userManager.AddToRoleAsync(user, roleName));
                });
            }
        }
    }

    private async Task SeedUserClaimsAsync(
        SeedGroup group,
        SeedSummary summary,
        CancellationToken cancellationToken)
    {
        var userClaims = group.Options.Users
            .Select(user => (user.UserName, user.Claims, user.ConfigurationPath))
            .Concat(group.Options.UserClaims
                .Select(user => (user.UserName, user.Claims, user.ConfigurationPath)));

        foreach (var userOptions in userClaims)
        {
            foreach (var claimOptions in userOptions.Claims)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = claimOptions.ConfigurationPath ?? userOptions.ConfigurationPath ?? group.Path;
                await RunOperationAsync(group.Name, path, "user claim", SafeKey(userOptions.UserName), summary, cancellationToken, async () =>
                {
                    if (claimOptions.ConfigurationError is not null)
                        return SeedResult.Failure(claimOptions.ConfigurationError);
                    if (string.IsNullOrWhiteSpace(userOptions.UserName))
                        return SeedResult.Failure("Username is required for user claim.");
                    if (!TryGetClaim(claimOptions, out var claim, out var error))
                        return SeedResult.Failure(error);

                    var user = await _userManager.FindByNameAsync(userOptions.UserName);
                    if (user is null)
                        return SeedResult.Skipped("Required user is unavailable.");

                    var existingClaims = await _userManager.GetClaimsAsync(user);
                    if (existingClaims.Any(existing =>
                            existing.Type == claim.Type && existing.Value == claim.Value))
                        return SeedResult.AlreadyExists("User claim already exists.");

                    return IdentityResultToOutcome(await _userManager.AddClaimAsync(user, claim));
                });
            }
        }
    }

    private async Task SeedRoleClaimsAsync(
        SeedGroup group,
        SeedSummary summary,
        CancellationToken cancellationToken)
    {
        foreach (var roleClaimsOptions in group.Options.RoleClaims)
        {
            foreach (var claimOptions in roleClaimsOptions.Claims)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = claimOptions.ConfigurationPath ?? roleClaimsOptions.ConfigurationPath ?? group.Path;
                await RunOperationAsync(group.Name, path, "role claim", SafeKey(roleClaimsOptions.Role), summary, cancellationToken, async () =>
                {
                    if (roleClaimsOptions.ConfigurationError is not null)
                        return SeedResult.Failure(roleClaimsOptions.ConfigurationError);
                    if (claimOptions.ConfigurationError is not null)
                        return SeedResult.Failure(claimOptions.ConfigurationError);
                    if (string.IsNullOrWhiteSpace(roleClaimsOptions.Role))
                        return SeedResult.Failure("Role name is required for role claim.");
                    if (!TryGetClaim(claimOptions, out var claim, out var error))
                        return SeedResult.Failure(error);

                    var role = await _roleManager.FindByNameAsync(roleClaimsOptions.Role);
                    if (role is null)
                        return SeedResult.Skipped("Required role is unavailable.");

                    var existingClaims = await _roleManager.GetClaimsAsync(role);
                    if (existingClaims.Any(existing =>
                            existing.Type == claim.Type && existing.Value == claim.Value))
                        return SeedResult.AlreadyExists("Role claim already exists.");

                    return IdentityResultToOutcome(await _roleManager.AddClaimAsync(role, claim));
                });
            }
        }
    }

    private async Task SeedInvitationsAsync(
        SeedGroup group,
        IInvitationService? invitationService,
        SeedSummary summary,
        CancellationToken cancellationToken)
    {
        if (group.Options.Invitations.Count == 0)
            return;

        foreach (var options in group.Options.Invitations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (invitationService is null &&
                Guid.TryParse(options.Code, out var configuredCode) && configuredCode != Guid.Empty)
            {
                summary.Skipped++;
                continue;
            }

            var path = options.ConfigurationPath ?? group.Path;
            await RunOperationAsync(group.Name, path, "invitation", "configured invitation", summary, cancellationToken, async () =>
            {
                if (options.ConfigurationError is not null)
                    return SeedResult.Failure(options.ConfigurationError);
                if (!Guid.TryParse(options.Code, out var code))
                    return SeedResult.Failure("Invitation code must be a valid GUID.");
                if (code == Guid.Empty)
                    return SeedResult.Failure("Invitation code must not be an empty GUID. Replace the placeholder value.");
                if (options.ExpiresIn is { } expiresIn && expiresIn < TimeSpan.Zero)
                    return SeedResult.Failure("Invitation expiry must not be negative.");
                if (options.Roles.Any(string.IsNullOrWhiteSpace))
                    return SeedResult.Failure("Invitation roles must not contain empty values.");
                if (!TryGetClaims(options.Claims, out var claims, out var error))
                    return SeedResult.Failure(error);
                if (invitationService is null)
                    return SeedResult.Skipped("Required invitation service is unavailable.");

                var codeText = code.ToString("D");
                if (await invitationService.GetByCodeAsync(codeText) is not null)
                    return SeedResult.AlreadyExists("Invitation already exists.");

                try
                {
                    await invitationService.CreateAsync(
                        email: options.Email,
                        roles: options.Roles,
                        claims: claims,
                        expiresIn: options.ExpiresIn,
                        metadata: options.Metadata,
                        code: code);
                    return SeedResult.Success();
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    if (await invitationService.GetByCodeAsync(codeText) is not null)
                        return SeedResult.AlreadyExists("Invitation already exists.");

                    throw;
                }
            });
        }
    }

    private async Task SeedCustomStagesAsync(
        SeedGroup group,
        SeedSummary summary,
        CancellationToken cancellationToken)
    {
        foreach (var stage in _stages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await stage.SeedAsync(new GroupContext(this, group, summary, cancellationToken), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                summary.Failed++;
                LogStageException(group.Name, SafeKey(stage.Name), exception.GetType().Name);
            }
        }
    }

    private async Task RunOperationAsync(
        string groupName,
        string configurationPath,
        string itemKind,
        string identifyingKey,
        SeedSummary summary,
        CancellationToken cancellationToken,
        Func<Task<SeedResult>> operation)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            var result = await operation();
            cancellationToken.ThrowIfCancellationRequested();
            switch (result.Outcome)
            {
                case SeedOutcome.Succeeded:
                    summary.Succeeded++;
                    LogOperationSucceeded(groupName, itemKind, identifyingKey, configurationPath);
                    break;
                case SeedOutcome.Failed:
                    summary.Failed++;
                    LogOperationFailed(groupName, itemKind, identifyingKey, configurationPath, result.Reason);
                    break;
                case SeedOutcome.Skipped:
                    summary.Skipped++;
                    LogOperationSkipped(groupName, itemKind, identifyingKey, configurationPath, result.Reason);
                    break;
                case SeedOutcome.AlreadyExists:
                    summary.Skipped++;
                    summary.AlreadyExisting++;
                    LogOperationAlreadyExists(groupName, itemKind, identifyingKey, configurationPath, result.Reason);
                    break;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            summary.Failed++;
            LogOperationException(groupName, itemKind, identifyingKey, configurationPath, exception.GetType().Name);
        }
    }

    private void RecordConfigurationFailure(
        SeedSummary summary,
        string groupName,
        string path,
        string itemKind,
        string reason)
    {
        summary.Failed++;
        LogConfigurationInvalid(groupName, itemKind, path, reason);
    }

    #region Logger Messages

    [LoggerMessage(1, LogLevel.Warning, "{Location}: Invitation seeding is configured but IInvitationService is not registered. Configured invitations: {Count}.")]
    private partial void LogInvitationServiceNotRegistered(int count, [CallerMemberName] string? location = null);

    [LoggerMessage(2, LogLevel.Information, "{Location}: OK. Succeeded: {Succeeded}; failed: {Failed}; skipped: {Skipped}.")]
    private partial void LogSeedingCompleted(int succeeded, int failed, int skipped, [CallerMemberName] string? location = null);

    [LoggerMessage(3, LogLevel.Warning, "{Location}: Partially completed. Succeeded: {Succeeded}; failed: {Failed}; skipped: {Skipped}.")]
    private partial void LogSeedingPartiallyCompleted(int succeeded, int failed, int skipped, [CallerMemberName] string? location = null);

    [LoggerMessage(4, LogLevel.Information, "{Location}: OK. Group: {GroupName}; item: {ItemKind}; key: {IdentifyingKey}; path: {ConfigurationPath}.")]
    private partial void LogOperationSucceeded(string groupName, string itemKind, string identifyingKey, string configurationPath, [CallerMemberName] string? location = null);

    [LoggerMessage(5, LogLevel.Warning, "{Location}: Failed. Group: {GroupName}; item: {ItemKind}; key: {IdentifyingKey}; path: {ConfigurationPath}; reason: {Reason}.")]
    private partial void LogOperationFailed(string groupName, string itemKind, string identifyingKey, string configurationPath, string? reason, [CallerMemberName] string? location = null);

    [LoggerMessage(6, LogLevel.Warning, "{Location}: Skipped. Group: {GroupName}; item: {ItemKind}; key: {IdentifyingKey}; path: {ConfigurationPath}; reason: {Reason}.")]
    private partial void LogOperationSkipped(string groupName, string itemKind, string identifyingKey, string configurationPath, string? reason, [CallerMemberName] string? location = null);

    [LoggerMessage(7, LogLevel.Error, "{Location}: Error. Group: {GroupName}; item: {ItemKind}; key: {IdentifyingKey}; path: {ConfigurationPath}; exception type: {ExceptionType}.")]
    private partial void LogOperationException(string groupName, string itemKind, string identifyingKey, string configurationPath, string exceptionType, [CallerMemberName] string? location = null);

    [LoggerMessage(8, LogLevel.Warning, "{Location}: Configuration invalid. Group: {GroupName}; item: {ItemKind}; path: {ConfigurationPath}; reason: {Reason}.")]
    private partial void LogConfigurationInvalid(string groupName, string itemKind, string configurationPath, string reason, [CallerMemberName] string? location = null);

    [LoggerMessage(9, LogLevel.Information, "{Location}: Exists. Group: {GroupName}; item: {ItemKind}; key: {IdentifyingKey}; path: {ConfigurationPath}; reason: {Reason}.")]
    private partial void LogOperationAlreadyExists(string groupName, string itemKind, string identifyingKey, string configurationPath, string? reason, [CallerMemberName] string? location = null);

    [LoggerMessage(10, LogLevel.Error, "{Location}: Stage error. Group: {GroupName}; stage: {StageName}; exception type: {ExceptionType}.")]
    private partial void LogStageException(string groupName, string stageName, string exceptionType, [CallerMemberName] string? location = null);

    #endregion

    private static SeedResult IdentityResultToOutcome(IdentityResult result)
    {
        return result.Succeeded
            ? SeedResult.Success()
            : SeedResult.Failure($"Identity operation returned {result.Errors.Count()} error(s).");
    }

    private static bool TryGetClaim(
        SeedClaimOptions options,
        out Claim claim,
        out string error)
    {
        claim = null!;
        if (string.IsNullOrWhiteSpace(options.Type))
        {
            error = "Claim type is required.";
            return false;
        }

        if (options.Value is null)
        {
            error = "Claim value is required.";
            return false;
        }

        claim = new Claim(options.Type, options.Value);
        error = string.Empty;
        return true;
    }

    private static bool TryGetClaims(
        IReadOnlyList<SeedClaimOptions> options,
        out IReadOnlyList<ClaimInfo> claims,
        out string error)
    {
        var result = new List<ClaimInfo>(options.Count);
        foreach (var claim in options)
        {
            if (claim.ConfigurationError is not null)
            {
                claims = Array.Empty<ClaimInfo>();
                error = claim.ConfigurationError;
                return false;
            }

            if (string.IsNullOrWhiteSpace(claim.Type) || claim.Value is null)
            {
                claims = Array.Empty<ClaimInfo>();
                error = "Invitation claim requires a type and value.";
                return false;
            }

            result.Add(new ClaimInfo { Type = claim.Type, Value = claim.Value });
        }

        claims = result;
        error = string.Empty;
        return true;
    }

    private static string SafeKey(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? "(unspecified)" : value;
    }

    private static IEnumerable<SeedGroup> ReadGroups(IConfigurationSection section)
    {
        foreach (var groupSection in section.GetChildren())
        {
            var options = new IdentitySeederGroupOptions
            {
                GroupName = groupSection.Key,
                ConfigurationPath = groupSection.Path
            };

            var order = groupSection["Order"];
            if (!string.IsNullOrWhiteSpace(order))
            {
                if (int.TryParse(order, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedOrder))
                    options.Order = parsedOrder;
                else
                    options.ConfigurationError = "Group Order must be an integer.";
            }

            foreach (var roleSection in groupSection.GetSection("Roles").GetChildren())
            {
                options.Roles.Add(new SeedRoleOptions
                {
                    Id = roleSection["Id"],
                    Name = roleSection["Name"],
                    ConfigurationPath = roleSection.Path
                });
            }

            foreach (var userSection in groupSection.GetSection("Users").GetChildren())
            {
                var user = new SeedUserOptions
                {
                    UserName = userSection["UserName"],
                    Email = userSection["Email"],
                    Password = userSection["Password"],
                    ConfigurationPath = userSection.Path
                };

                var emailConfirmed = userSection["EmailConfirmed"];
                if (!string.IsNullOrWhiteSpace(emailConfirmed))
                {
                    if (bool.TryParse(emailConfirmed, out var parsedEmailConfirmed))
                        user.EmailConfirmed = parsedEmailConfirmed;
                    else
                        user.ConfigurationError = "EmailConfirmed must be a boolean.";
                }

                foreach (var roleSection in userSection.GetSection("Roles").GetChildren())
                {
                    user.Roles.Add(roleSection.Value ?? string.Empty);
                    user.RoleConfigurationPaths.Add(roleSection.Path);
                }

                user.Claims.AddRange(ReadClaims(userSection.GetSection("Claims")));
                options.Users.Add(user);
            }

            foreach (var userClaimsSection in groupSection.GetSection("UserClaims").GetChildren())
            {
                var userClaims = new SeedUserClaimsOptions
                {
                    UserName = userClaimsSection["UserName"],
                    ConfigurationPath = userClaimsSection.Path
                };
                userClaims.Claims.AddRange(ReadClaims(userClaimsSection.GetSection("Claims")));
                options.UserClaims.Add(userClaims);
            }

            foreach (var roleClaimsSection in groupSection.GetSection("RoleClaims").GetChildren())
            {
                var roleClaims = new SeedRoleClaimsOptions
                {
                    Role = roleClaimsSection["Role"],
                    ConfigurationPath = roleClaimsSection.Path
                };
                roleClaims.Claims.AddRange(ReadClaims(roleClaimsSection.GetSection("Claims")));
                options.RoleClaims.Add(roleClaims);
            }

            foreach (var invitationSection in groupSection.GetSection("Invitations").GetChildren())
            {
                var invitation = new SeedInvitationOptions
                {
                    Code = invitationSection["Code"],
                    Email = invitationSection["Email"],
                    Metadata = invitationSection["Metadata"],
                    ConfigurationPath = invitationSection.Path
                };
                invitation.Roles.AddRange(ReadStrings(invitationSection.GetSection("Roles")));

                var expiresIn = invitationSection["ExpiresIn"];
                if (!string.IsNullOrWhiteSpace(expiresIn))
                {
                    if (TimeSpan.TryParse(expiresIn, CultureInfo.InvariantCulture, out var parsedExpiresIn))
                        invitation.ExpiresIn = parsedExpiresIn;
                    else
                        invitation.ConfigurationError = "ExpiresIn must be a valid TimeSpan.";
                }

                invitation.Claims.AddRange(ReadClaims(invitationSection.GetSection("Claims")));
                options.Invitations.Add(invitation);
            }

            yield return new SeedGroup(groupSection.Key, options, groupSection.Path, groupSection);
        }
    }

    private static IEnumerable<string> ReadStrings(IConfigurationSection section)
    {
        return section.GetChildren().Select(child => child.Value ?? string.Empty);
    }

    private static IEnumerable<SeedClaimOptions> ReadClaims(IConfigurationSection section)
    {
        foreach (var claimSection in section.GetChildren())
        {
            yield return new SeedClaimOptions
            {
                Type = claimSection["Type"],
                Value = claimSection["Value"],
                ConfigurationPath = claimSection.Path
            };
        }
    }

    private sealed record SeedGroup(
        string Name,
        IdentitySeederGroupOptions Options,
        string Path,
        IConfigurationSection Section);

    private sealed class SeedSummary
    {
        public int Succeeded { get; set; }
        public int Failed { get; set; }
        public int Skipped { get; set; }
        public int AlreadyExisting { get; set; }
    }

    private sealed class GroupContext(
        IdentitySeeder<TUser> seeder,
        SeedGroup group,
        SeedSummary summary,
        CancellationToken cancellationToken) : ISeedGroupContext
    {
        public string GroupName => group.Name;

        public string Path => group.Path;

        public IEnumerable<SeedItem<T>> Items<T>(string key) where T : new()
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(key);

            foreach (var itemSection in group.Section.GetSection(key).GetChildren())
            {
                T value;
                string? error = null;
                try
                {
                    value = itemSection.Get<T>() ?? new T();
                }
                catch (Exception)
                {
                    // Binder exception messages can include configured values, so they are not surfaced.
                    value = new T();
                    error = $"Configuration could not be bound to {typeof(T).Name}.";
                }

                yield return new SeedItem<T>(value, itemSection.Path, error);
            }
        }

        public Task RunAsync(
            string itemKind,
            string path,
            string identifyingKey,
            Func<Task<SeedResult>> operation)
        {
            ArgumentNullException.ThrowIfNull(operation);

            return seeder.RunOperationAsync(
                group.Name,
                string.IsNullOrWhiteSpace(path) ? group.Path : path,
                SafeKey(itemKind),
                SafeKey(identifyingKey),
                summary,
                cancellationToken,
                operation);
        }

        public Task RunAsync<T>(
            SeedItem<T> item,
            string itemKind,
            string identifyingKey,
            Func<Task<SeedResult>> operation)
        {
            ArgumentNullException.ThrowIfNull(item);
            ArgumentNullException.ThrowIfNull(operation);

            var error = item.Error;
            return RunAsync(
                itemKind,
                item.Path,
                identifyingKey,
                error is null ? operation : () => Task.FromResult(SeedResult.Failure(error)));
        }
    }
}
