using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Otomo.Core.Entities;

namespace Otomo.Persistence;

/// <summary>Gives the ASP.NET Identity tables otomo's names (snake_case, no <c>asp_net_</c> prefix).</summary>
internal static class IdentityTables
{
    public static void Configure(ModelBuilder b)
    {
        b.Entity<User>(e =>
        {
            e.ToTable("users");
            e.Property(u => u.DisplayName).HasMaxLength(100);
        });
        b.Entity<IdentityRole<Guid>>().ToTable("roles");
        b.Entity<IdentityUserRole<Guid>>().ToTable("user_roles");
        b.Entity<IdentityUserClaim<Guid>>().ToTable("user_claims");
        b.Entity<IdentityUserLogin<Guid>>().ToTable("user_logins");
        b.Entity<IdentityUserToken<Guid>>().ToTable("user_tokens");
        b.Entity<IdentityRoleClaim<Guid>>().ToTable("role_claims");
    }
}
