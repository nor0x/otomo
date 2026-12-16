using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Otomo.Core.Entities;

namespace Otomo.Persistence;

/// <summary>
/// Gives the ASP.NET Identity tables otomo's names (snake_case, no <c>asp_net_</c> prefix), and states Identity's schema
/// version 3 (passkeys, spec 03 API-11). Identity picks its schema from the application's <c>IdentityOptions</c>, which a
/// design-time or test context does not have; stating it here gives every context the same model as the server, which
/// sets <c>Stores.SchemaVersion</c> to version 3.
/// </summary>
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
        // Version 2: key lengths of external logins and tokens, and the phone number's length.
        b.Entity<User>().Property(u => u.PhoneNumber).HasMaxLength(256);
        b.Entity<IdentityUserLogin<Guid>>(e =>
        {
            e.Property(l => l.LoginProvider).HasMaxLength(128);
            e.Property(l => l.ProviderKey).HasMaxLength(128);
        });
        b.Entity<IdentityUserToken<Guid>>(e =>
        {
            e.Property(t => t.LoginProvider).HasMaxLength(128);
            e.Property(t => t.Name).HasMaxLength(128);
        });
        // Version 3: passkeys, their data as one JSON column.
        b.Entity<IdentityUserPasskey<Guid>>(e =>
        {
            e.ToTable("user_passkeys");
            e.HasKey(p => p.CredentialId);
            e.Property(p => p.CredentialId).HasMaxLength(1024); // WebAuthn: at most 1023 bytes
            e.ComplexProperty(p => p.Data, d => d.ToJson());
            e.HasOne<User>().WithMany().HasForeignKey(p => p.UserId).IsRequired();
        });
    }
}
