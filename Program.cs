using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.EntityFrameworkCore;
using MMGC.Core.Entities;
using MMGC.Data;
using MMGC.Web.Models;
using MMGC.Web.Services;

if (IsDevelopmentEnvironment())
{
    LoadDotEnv();
}

var builder = WebApplication.CreateBuilder(args);

if (builder.Environment.IsDevelopment())
{
    LoadDotEnv(builder.Environment.ContentRootPath);
}

builder.Configuration.AddEnvironmentVariables();

// Add services to the container.
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException("Connection string 'DefaultConnection' not found. Add ConnectionStrings__DefaultConnection to .env or environment variables.");
}

builder.Services.AddDbContext<ApplicationDbContext>(options =>
    options.UseSqlServer(connectionString, sqlOptions =>
        sqlOptions.EnableRetryOnFailure(
            maxRetryCount: 5,
            maxRetryDelay: TimeSpan.FromSeconds(10),
            errorNumbersToAdd: null)));

builder.Services.AddIdentity<ApplicationUser, IdentityRole>(options =>
{
    options.SignIn.RequireConfirmedAccount = true;
    options.SignIn.RequireConfirmedEmail = true;
    options.User.RequireUniqueEmail = true;
    options.Password.RequireDigit = true;
    options.Password.RequireLowercase = true;
    options.Password.RequireUppercase = true;
    options.Password.RequireNonAlphanumeric = false;
    options.Password.RequiredLength = 8;
    options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
    options.Lockout.MaxFailedAccessAttempts = 5;
    options.Lockout.AllowedForNewUsers = true;
})
.AddEntityFrameworkStores<ApplicationDbContext>()
.AddDefaultTokenProviders()
.AddDefaultUI();

builder.Services.Configure<BrevoSettings>(builder.Configuration.GetSection("BrevoSettings"));
builder.Services.AddTransient<IEmailService, BrevoEmailService>();
builder.Services.AddTransient<IEmailSender, IdentityEmailSender>();

builder.Services.AddRazorPages();

var app = builder.Build();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseStaticFiles();

app.UseRouting();

app.UseAuthentication();
app.UseAuthorization();

app.MapRazorPages();

// Seed initial data (Admin role, etc.)
using (var scope = app.Services.CreateScope())
{
    var services = scope.ServiceProvider;
    try
    {
        var context = services.GetRequiredService<ApplicationDbContext>();
        var roleManager = services.GetRequiredService<RoleManager<IdentityRole>>();
        var userManager = services.GetRequiredService<UserManager<ApplicationUser>>();

        context.Database.Migrate();

        // Ensure roles exist
        string[] roleNames = { "Admin", "Doctor", "Nurse", "Patient", "Staff", "Reception", "LabTechnician", "Accounts" };
        foreach (var roleName in roleNames)
        {
            if (!roleManager.RoleExistsAsync(roleName).GetAwaiter().GetResult())
            {
                roleManager.CreateAsync(new IdentityRole(roleName)).GetAwaiter().GetResult();
            }
        }

        var adminEmail = builder.Configuration["SeedAdmin:Email"];
        var adminPassword = builder.Configuration["SeedAdmin:Password"];
        if (!string.IsNullOrWhiteSpace(adminEmail) && !string.IsNullOrWhiteSpace(adminPassword))
        {
            EnsureSingleAdminUser(context, userManager, adminEmail, adminPassword, builder.Configuration["SeedAdmin:FullName"] ?? "Hospital Admin")
                .GetAwaiter()
                .GetResult();
        }

        var staffEmail = builder.Configuration["SeedStaff:Email"];
        var staffPassword = builder.Configuration["SeedStaff:Password"];
        if (!string.IsNullOrWhiteSpace(staffEmail) && !string.IsNullOrWhiteSpace(staffPassword))
        {
            EnsureSeedStaffUser(
                    context,
                    userManager,
                    staffEmail,
                    staffPassword,
                    builder.Configuration["SeedStaff:FullName"] ?? "Staff User",
                    builder.Configuration["SeedStaff:StaffRole"] ?? "Nurse",
                    builder.Configuration["SeedStaff:Department"] ?? "Nursing")
                .GetAwaiter()
                .GetResult();
        }

        RepairUserRoleMemberships(context, userManager, adminEmail).GetAwaiter().GetResult();

        if (builder.Configuration.GetValue<bool>("SeedData:SeedDemoDoctors") && !context.Doctors.Any())
        {
            var doctorEmails = new[] { "dr.smith@mmgc.com", "dr.jane@mmgc.com" };
            var names = new[] { "Dr. John Smith", "Dr. Jane Doe" };
            var specializations = new[] { "Cardiology", "Pediatrics" };
            var demoDoctorPassword = builder.Configuration["SeedData:DemoDoctorPassword"];
            if (string.IsNullOrWhiteSpace(demoDoctorPassword))
            {
                throw new InvalidOperationException("SeedData__DemoDoctorPassword is required when SeedData__SeedDemoDoctors=true.");
            }

            for (int i = 0; i < doctorEmails.Length; i++)
            {
                var docEmail = doctorEmails[i];
                var docUser = userManager.FindByEmailAsync(docEmail).GetAwaiter().GetResult();
                if (docUser == null)
                {
                    docUser = new ApplicationUser
                    {
                        UserName = docEmail,
                        Email = docEmail,
                        FullName = names[i],
                        EmailConfirmed = true,
                        Role = "Doctor"
                    };
                    var docResult = userManager.CreateAsync(docUser, demoDoctorPassword).GetAwaiter().GetResult();
                    if (docResult.Succeeded)
                    {
                        userManager.AddToRoleAsync(docUser, "Doctor").GetAwaiter().GetResult();
                        context.Doctors.Add(new Doctor
                        {
                            ApplicationUserId = docUser.Id,
                            Specialization = specializations[i],
                            ExperienceYears = 5 + i * 2,
                            ConsultationFee = 50 + i * 25,
                            IsActive = true
                        });
                    }
                }
            }
            context.SaveChanges();
        }
    }
    catch (Exception ex)
    {
        var logger = services.GetRequiredService<ILogger<Program>>();
        logger.LogError(ex, "An error occurred while seeding the database.");
    }
}

app.Run();

static async Task EnsureSingleAdminUser(
    ApplicationDbContext context,
    UserManager<ApplicationUser> userManager,
    string adminEmail,
    string adminPassword,
    string adminFullName)
{
    var normalizedAdminEmail = adminEmail.ToUpperInvariant();
    var oldAdmin = await userManager.FindByEmailAsync("admin@mmgc.com");
    if (oldAdmin != null && oldAdmin.NormalizedEmail != normalizedAdminEmail)
    {
        await RemoveAllUserAccessAsync(userManager, oldAdmin);
        var deleteResult = await userManager.DeleteAsync(oldAdmin);
        if (!deleteResult.Succeeded)
        {
            oldAdmin.Role = null;
            oldAdmin.EmailConfirmed = false;
            oldAdmin.LockoutEnabled = true;
            oldAdmin.LockoutEnd = DateTimeOffset.MaxValue;
            await userManager.UpdateAsync(oldAdmin);
        }
    }

    var adminUser = await userManager.FindByEmailAsync(adminEmail);
    if (adminUser == null)
    {
        adminUser = new ApplicationUser
        {
            UserName = adminEmail,
            Email = adminEmail,
            FullName = adminFullName,
            EmailConfirmed = true,
            Role = "Admin"
        };

        var createResult = await userManager.CreateAsync(adminUser, adminPassword);
        if (!createResult.Succeeded)
        {
            throw new InvalidOperationException("Seed admin could not be created: " + string.Join("; ", createResult.Errors.Select(error => error.Description)));
        }
    }
    else
    {
        adminUser.UserName = adminEmail;
        adminUser.Email = adminEmail;
        adminUser.FullName = adminFullName;
        adminUser.EmailConfirmed = true;
        adminUser.Role = "Admin";
        var updateResult = await userManager.UpdateAsync(adminUser);
        if (!updateResult.Succeeded)
        {
            throw new InvalidOperationException("Seed admin could not be updated: " + string.Join("; ", updateResult.Errors.Select(error => error.Description)));
        }

        var resetToken = await userManager.GeneratePasswordResetTokenAsync(adminUser);
        var resetResult = await userManager.ResetPasswordAsync(adminUser, resetToken, adminPassword);
        if (!resetResult.Succeeded)
        {
            throw new InvalidOperationException("Seed admin password could not be reset: " + string.Join("; ", resetResult.Errors.Select(error => error.Description)));
        }
    }

    if (!await userManager.IsInRoleAsync(adminUser, "Admin"))
    {
        var roleResult = await userManager.AddToRoleAsync(adminUser, "Admin");
        if (!roleResult.Succeeded)
        {
            throw new InvalidOperationException("Seed admin role could not be assigned: " + string.Join("; ", roleResult.Errors.Select(error => error.Description)));
        }
    }

    var adminUsers = await userManager.GetUsersInRoleAsync("Admin");
    foreach (var user in adminUsers.Where(user => user.NormalizedEmail != normalizedAdminEmail))
    {
        await userManager.RemoveFromRoleAsync(user, "Admin");
        if (user.Role == "Admin")
        {
            user.Role = null;
            await userManager.UpdateAsync(user);
        }
    }

    await context.SaveChangesAsync();
}

static async Task EnsureSeedStaffUser(
    ApplicationDbContext context,
    UserManager<ApplicationUser> userManager,
    string staffEmail,
    string staffPassword,
    string staffFullName,
    string staffRole,
    string department)
{
    var identityRole = ResolveIdentityRoleName(staffRole);
    if (string.IsNullOrWhiteSpace(identityRole))
    {
        throw new InvalidOperationException($"Seed staff role '{staffRole}' is not mapped to an Identity role.");
    }

    var staffUser = await userManager.FindByEmailAsync(staffEmail);
    if (staffUser == null)
    {
        staffUser = new ApplicationUser
        {
            UserName = staffEmail,
            Email = staffEmail,
            FullName = staffFullName,
            EmailConfirmed = true,
            Role = staffRole,
            LockoutEnd = null
        };

        var createResult = await userManager.CreateAsync(staffUser, staffPassword);
        if (!createResult.Succeeded)
        {
            throw new InvalidOperationException("Seed staff could not be created: " + string.Join("; ", createResult.Errors.Select(error => error.Description)));
        }
    }
    else
    {
        staffUser.UserName = staffEmail;
        staffUser.Email = staffEmail;
        staffUser.FullName = staffFullName;
        staffUser.EmailConfirmed = true;
        staffUser.Role = staffRole;
        staffUser.LockoutEnd = null;

        var updateResult = await userManager.UpdateAsync(staffUser);
        if (!updateResult.Succeeded)
        {
            throw new InvalidOperationException("Seed staff could not be updated: " + string.Join("; ", updateResult.Errors.Select(error => error.Description)));
        }

        var resetToken = await userManager.GeneratePasswordResetTokenAsync(staffUser);
        var resetResult = await userManager.ResetPasswordAsync(staffUser, resetToken, staffPassword);
        if (!resetResult.Succeeded)
        {
            throw new InvalidOperationException("Seed staff password could not be reset: " + string.Join("; ", resetResult.Errors.Select(error => error.Description)));
        }
    }

    var currentRoles = await userManager.GetRolesAsync(staffUser);
    var rolesToRemove = currentRoles.Where(role => role != identityRole).ToList();
    if (rolesToRemove.Count > 0)
    {
        var removeResult = await userManager.RemoveFromRolesAsync(staffUser, rolesToRemove);
        if (!removeResult.Succeeded)
        {
            throw new InvalidOperationException("Seed staff extra roles could not be removed: " + string.Join("; ", removeResult.Errors.Select(error => error.Description)));
        }
    }

    if (!await userManager.IsInRoleAsync(staffUser, identityRole))
    {
        var roleResult = await userManager.AddToRoleAsync(staffUser, identityRole);
        if (!roleResult.Succeeded)
        {
            throw new InvalidOperationException("Seed staff role could not be assigned: " + string.Join("; ", roleResult.Errors.Select(error => error.Description)));
        }
    }

    var staffMember = await context.StaffMembers.FirstOrDefaultAsync(staff => staff.ApplicationUserId == staffUser.Id);
    if (staffMember == null)
    {
        context.StaffMembers.Add(new Staff
        {
            ApplicationUserId = staffUser.Id,
            StaffRole = staffRole,
            Department = department,
            IsActive = true,
            JoinedDate = DateTime.UtcNow,
            DefaultGmailPassword = staffPassword,
            PhoneNumber = staffUser.PhoneNumber
        });
    }
    else
    {
        staffMember.StaffRole = staffRole;
        staffMember.Department = department;
        staffMember.IsActive = true;
        staffMember.DefaultGmailPassword = staffPassword;
        staffMember.PhoneNumber = staffUser.PhoneNumber;
    }

    await context.SaveChangesAsync();
}

static async Task RepairUserRoleMemberships(ApplicationDbContext context, UserManager<ApplicationUser> userManager, string? seedAdminEmail)
{
    var users = await context.Users
        .Where(user => !string.IsNullOrWhiteSpace(user.Role))
        .ToListAsync();

    foreach (var user in users)
    {
        if (user.Role == "Admin" && !string.Equals(user.Email, seedAdminEmail, StringComparison.OrdinalIgnoreCase))
        {
            continue;
        }

        var identityRole = ResolveIdentityRoleName(user.Role!);
        if (string.IsNullOrWhiteSpace(identityRole))
        {
            continue;
        }

        if (!await userManager.IsInRoleAsync(user, identityRole))
        {
            await userManager.AddToRoleAsync(user, identityRole);
        }
    }
}

static string? ResolveIdentityRoleName(string userRole)
{
    return userRole switch
    {
        "Receptionist" => "Reception",
        "Accountant" => "Accounts",
        "LabTechnician" => "LabTechnician",
        "Admin" => "Admin",
        "Doctor" => "Doctor",
        "Nurse" => "Nurse",
        "Patient" => "Patient",
        "Staff" => "Staff",
        "Reception" => "Reception",
        "Accounts" => "Accounts",
        _ => null
    };
}

static async Task RemoveAllUserAccessAsync(UserManager<ApplicationUser> userManager, ApplicationUser user)
{
    var roles = await userManager.GetRolesAsync(user);
    if (roles.Count > 0)
    {
        await userManager.RemoveFromRolesAsync(user, roles);
    }

    var claims = await userManager.GetClaimsAsync(user);
    foreach (var claim in claims)
    {
        await userManager.RemoveClaimAsync(user, claim);
    }

    var logins = await userManager.GetLoginsAsync(user);
    foreach (var login in logins)
    {
        await userManager.RemoveLoginAsync(user, login.LoginProvider, login.ProviderKey);
    }

    await userManager.UpdateSecurityStampAsync(user);
}

static void LoadDotEnv(string? startPath = null)
{
    var searchRoots = new[]
    {
        startPath,
        Directory.GetCurrentDirectory(),
        AppContext.BaseDirectory
    }
    .Where(path => !string.IsNullOrWhiteSpace(path))
    .Select(path => Path.GetFullPath(path!))
    .Distinct(StringComparer.OrdinalIgnoreCase);

    foreach (var root in searchRoots)
    {
        var directory = File.Exists(root) ? Directory.GetParent(root) : new DirectoryInfo(root);
        while (directory != null)
        {
            var envPath = Path.Combine(directory.FullName, ".env");
            if (File.Exists(envPath))
            {
                LoadDotEnvFile(envPath);
                return;
            }

            directory = directory.Parent;
        }
    }
}

static void LoadDotEnvFile(string path)
{
    foreach (var rawLine in File.ReadAllLines(path))
    {
        var line = rawLine.Trim();
        if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#'))
        {
            continue;
        }

        var equalsIndex = line.IndexOf('=');
        if (equalsIndex <= 0)
        {
            continue;
        }

        var key = line[..equalsIndex].Trim();
        var value = line[(equalsIndex + 1)..].Trim();
        if (IsEnvironmentNameKey(key))
        {
            continue;
        }

        if ((value.StartsWith('"') && value.EndsWith('"')) || (value.StartsWith('\'') && value.EndsWith('\'')))
        {
            value = value[1..^1];
        }

        Environment.SetEnvironmentVariable(key, value);
    }
}

static bool IsEnvironmentNameKey(string key)
{
    return string.Equals(key, "ASPNETCORE_ENVIRONMENT", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(key, "DOTNET_ENVIRONMENT", StringComparison.OrdinalIgnoreCase);
}

static bool IsDevelopmentEnvironment()
{
    var environmentName = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ??
                          Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT");

    return string.Equals(environmentName, "Development", StringComparison.OrdinalIgnoreCase);
}
