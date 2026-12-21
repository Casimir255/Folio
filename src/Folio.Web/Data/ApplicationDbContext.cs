using Folio.Web.Domain;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Folio.Web.Data;

public class ApplicationDbContext(DbContextOptions<ApplicationDbContext> options) : IdentityDbContext(options)
{
    public DbSet<Book> Books => Set<Book>();
    public DbSet<ReadingProgress> ReadingProgress => Set<ReadingProgress>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        builder.Entity<Book>(b =>
        {
            b.HasIndex(x => new { x.OwnerId, x.Sha256 }).IsUnique();
            b.HasIndex(x => new { x.OwnerId, x.AddedAt });
            b.Property(x => x.Title).HasMaxLength(500);
            b.Property(x => x.Authors).HasMaxLength(500);
            b.Property(x => x.FileName).HasMaxLength(260);
            b.Property(x => x.Sha256).HasMaxLength(64);
            // SQLite cannot order by DateTimeOffset natively; store as ticks.
            b.Property(x => x.AddedAt).HasConversion(v => v.UtcTicks, v => new DateTimeOffset(v, TimeSpan.Zero));
        });

        builder.Entity<ReadingProgress>(p =>
        {
            p.HasKey(x => new { x.UserId, x.BookId });
            p.HasOne(x => x.Book).WithMany(b => b.Progress).HasForeignKey(x => x.BookId).OnDelete(DeleteBehavior.Cascade);
            p.Property(x => x.UpdatedAt).HasConversion(v => v.UtcTicks, v => new DateTimeOffset(v, TimeSpan.Zero));
        });
    }
}
