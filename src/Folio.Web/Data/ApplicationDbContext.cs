using Folio.Web.Domain;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Folio.Web.Data;

public class ApplicationDbContext(DbContextOptions<ApplicationDbContext> options) : IdentityDbContext(options)
{
    public DbSet<Book> Books => Set<Book>();
    public DbSet<ReadingProgress> ReadingProgress => Set<ReadingProgress>();
    public DbSet<BookTag> BookTags => Set<BookTag>();
    public DbSet<DismissedTag> DismissedTags => Set<DismissedTag>();
    public DbSet<Shelf> Shelves => Set<Shelf>();
    public DbSet<ShelfBook> ShelfBooks => Set<ShelfBook>();
    public DbSet<Annotation> Annotations => Set<Annotation>();
    public DbSet<AppSetting> AppSettings => Set<AppSetting>();
    public DbSet<UserPreference> UserPreferences => Set<UserPreference>();
    public DbSet<SeriesInfo> SeriesInfos => Set<SeriesInfo>();
    public DbSet<ReaderFont> ReaderFonts => Set<ReaderFont>();
    public DbSet<ReadingDay> ReadingDays => Set<ReadingDay>();
    public DbSet<BookCast> BookCasts => Set<BookCast>();
    public DbSet<Job> Jobs => Set<Job>();
    public DbSet<ChapterSummary> ChapterSummaries => Set<ChapterSummary>();
    public DbSet<BookInsight> BookInsights => Set<BookInsight>();
    public DbSet<BookVector> BookVectors => Set<BookVector>();
    public DbSet<Invite> Invites => Set<Invite>();
    public DbSet<ActivityEntry> Activity => Set<ActivityEntry>();
    public DbSet<DismissedDuplicate> DismissedDuplicates => Set<DismissedDuplicate>();

    public DbSet<LibraryFolder> LibraryFolders => Set<LibraryFolder>();
    public DbSet<FolderFile> FolderFiles => Set<FolderFile>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        builder.Entity<Book>(b =>
        {
            b.HasIndex(x => new { x.OwnerId, x.Sha256 }).IsUnique();
            b.HasIndex(x => new { x.OwnerId, x.AddedAt });
            b.HasIndex(x => x.Shared);
            b.Property(x => x.Title).HasMaxLength(500);
            b.Property(x => x.Authors).HasMaxLength(500);
            b.Property(x => x.FileName).HasMaxLength(260);
            b.Property(x => x.Sha256).HasMaxLength(64);
            b.Property(x => x.AddedAt).HasConversion(Ticks);
            b.Property(x => x.IndexedAt).HasConversion(NullableTicks);
            b.Property(x => x.Format).HasConversion<string>().HasMaxLength(10);
            b.Property(x => x.Series).HasMaxLength(300);
            b.Property(x => x.SortTitle).HasMaxLength(500);
            b.Property(x => x.Isbn).HasMaxLength(20);
        });

        builder.Entity<BookTag>(t =>
        {
            t.HasKey(x => new { x.BookId, x.Name });
            t.Property(x => x.Name).HasMaxLength(60);
            t.HasOne(x => x.Book).WithMany(b => b.Tags).HasForeignKey(x => x.BookId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<DismissedTag>(t =>
        {
            t.HasKey(x => new { x.BookId, x.Name });
            t.Property(x => x.Name).HasMaxLength(60).UseCollation("NOCASE");
            t.HasOne(x => x.Book).WithMany().HasForeignKey(x => x.BookId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<Shelf>(s =>
        {
            s.HasIndex(x => new { x.OwnerId, x.Position });
            s.Property(x => x.Name).HasMaxLength(100);
            s.Property(x => x.Description).HasMaxLength(1000);
            s.Property(x => x.Wood).HasMaxLength(20);
            s.Property(x => x.Decor).HasMaxLength(20);
            s.Property(x => x.Sort).HasConversion<string>().HasMaxLength(20);
            s.Property(x => x.CreatedAt).HasConversion(Ticks);
        });

        builder.Entity<ShelfBook>(sb =>
        {
            sb.HasKey(x => new { x.ShelfId, x.BookId });
            sb.HasOne(x => x.Shelf).WithMany(s => s.Books).HasForeignKey(x => x.ShelfId).OnDelete(DeleteBehavior.Cascade);
            sb.HasOne(x => x.Book).WithMany(b => b.Shelves).HasForeignKey(x => x.BookId).OnDelete(DeleteBehavior.Cascade);
            sb.Property(x => x.AddedAt).HasConversion(Ticks);
        });

        builder.Entity<Annotation>(a =>
        {
            a.HasIndex(x => new { x.UserId, x.BookId });
            a.HasOne(x => x.Book).WithMany(b => b.Annotations).HasForeignKey(x => x.BookId).OnDelete(DeleteBehavior.Cascade);
            a.Property(x => x.Kind).HasConversion<string>().HasMaxLength(10);
            a.Property(x => x.Location).HasMaxLength(2000);
            a.Property(x => x.Quote).HasMaxLength(4000);
            a.Property(x => x.Note).HasMaxLength(8000);
            a.Property(x => x.Color).HasMaxLength(10);
            a.Property(x => x.Chapter).HasMaxLength(300);
            a.Property(x => x.CreatedAt).HasConversion(Ticks);
            a.Property(x => x.UpdatedAt).HasConversion(Ticks);
        });

        builder.Entity<ReadingProgress>(p =>
        {
            p.HasKey(x => new { x.UserId, x.BookId });
            p.HasOne(x => x.Book).WithMany(b => b.Progress).HasForeignKey(x => x.BookId).OnDelete(DeleteBehavior.Cascade);
            p.Property(x => x.UpdatedAt).HasConversion(Ticks);
            p.Property(x => x.FinishedAt).HasConversion(NullableTicks);
        });

        builder.Entity<AppSetting>(x => { x.HasKey(s => s.Key); x.Property(s => s.Key).HasMaxLength(100); });
        builder.Entity<UserPreference>(x => x.HasKey(p => p.UserId));
        builder.Entity<SeriesInfo>(x =>
        {
            x.HasKey(s => s.Key);
            x.Property(s => s.Key).HasMaxLength(300);
            x.Property(s => s.CheckedAt).HasConversion(Ticks);
        });
        builder.Entity<ReaderFont>(x =>
        {
            x.HasIndex(f => f.UserId);
            x.Property(f => f.Name).HasMaxLength(80);
            x.Property(f => f.ContentType).HasMaxLength(20);
        });
        builder.Entity<ReadingDay>(x =>
        {
            x.HasKey(d => new { d.UserId, d.Date, d.BookId });
            x.Property(d => d.Date).HasMaxLength(10);
            x.HasOne(d => d.Book).WithMany().HasForeignKey(d => d.BookId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<Job>(x =>
        {
            x.HasIndex(j => new { j.Status, j.Priority, j.Id });
            x.HasIndex(j => new { j.Kind, j.BookId });
            x.Property(j => j.Kind).HasMaxLength(40);
            x.Property(j => j.Status).HasConversion<string>().HasMaxLength(12);
            x.Property(j => j.CreatedAt).HasConversion(Ticks);
            x.Property(j => j.StartedAt).HasConversion(NullableTicks);
            x.Property(j => j.FinishedAt).HasConversion(NullableTicks);
        });
        builder.Entity<ChapterSummary>(x =>
        {
            x.HasKey(c => new { c.BookId, c.Ordinal });
            x.HasOne(c => c.Book).WithMany().HasForeignKey(c => c.BookId).OnDelete(DeleteBehavior.Cascade);
            x.Property(c => c.CreatedAt).HasConversion(Ticks);
        });
        builder.Entity<BookVector>(x =>
        {
            x.HasIndex(v => new { v.BookId, v.Ordinal });
            x.Property(v => v.Model).HasMaxLength(200);
            x.HasOne(v => v.Book).WithMany().HasForeignKey(v => v.BookId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<BookInsight>(x =>
        {
            x.HasKey(i => new { i.BookId, i.Kind, i.Key });
            x.Property(i => i.Kind).HasMaxLength(40);
            x.Property(i => i.Key).HasMaxLength(300);
            x.Property(i => i.Model).HasMaxLength(200);
            x.HasOne(i => i.Book).WithMany().HasForeignKey(i => i.BookId).OnDelete(DeleteBehavior.Cascade);
            x.Property(i => i.CreatedAt).HasConversion(Ticks);
        });
        builder.Entity<BookCast>(x =>
        {
            x.HasKey(c => new { c.UserId, c.BookId });
            x.HasOne(c => c.Book).WithMany().HasForeignKey(c => c.BookId).OnDelete(DeleteBehavior.Cascade);
            x.Property(c => c.UpdatedAt).HasConversion(Ticks);
        });
        builder.Entity<Invite>(x =>
        {
            x.HasIndex(i => i.TokenHash).IsUnique();
            x.Property(i => i.TokenHash).HasMaxLength(64);
            x.Property(i => i.Note).HasMaxLength(100);
            x.Property(i => i.UsedBy).HasMaxLength(256);
            x.Property(i => i.CreatedAt).HasConversion(Ticks);
            x.Property(i => i.ExpiresAt).HasConversion(Ticks);
            x.Property(i => i.UsedAt).HasConversion(NullableTicks);
        });
        builder.Entity<ActivityEntry>(x =>
        {
            x.HasIndex(a => new { a.Kind, a.Id });
            x.Property(a => a.Kind).HasConversion<string>().HasMaxLength(20);
            x.Property(a => a.Who).HasMaxLength(256);
            x.Property(a => a.What).HasMaxLength(500);
            x.Property(a => a.Ip).HasMaxLength(60);
            x.Property(a => a.At).HasConversion(Ticks);
        });
        builder.Entity<LibraryFolder>(x =>
        {
            x.Property(f => f.Path).HasMaxLength(1000);
            x.Property(f => f.ScannedAt).HasConversion(NullableTicks);
            x.HasOne<Microsoft.AspNetCore.Identity.IdentityUser>().WithMany().HasForeignKey(f => f.OwnerId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<FolderFile>(x =>
        {
            x.HasKey(f => new { f.FolderId, f.Path });
            x.Property(f => f.State).HasConversion<string>().HasMaxLength(12);
            x.Property(f => f.MissingSince).HasConversion(NullableTicks);
            x.HasOne(f => f.Folder).WithMany().HasForeignKey(f => f.FolderId).OnDelete(DeleteBehavior.Cascade);
            // A book removed in Folio leaves its row behind, so the next look at the folder doesn't add it again.
            x.HasOne(f => f.Book).WithMany().HasForeignKey(f => f.BookId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<DismissedDuplicate>(x => { x.HasKey(d => new { d.OwnerId, d.Key }); x.Property(d => d.Key).HasMaxLength(600); });
    }

    // SQLite cannot order or compare DateTimeOffset natively, so store UTC ticks.
    private static readonly Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTimeOffset, long> Ticks =
        new(v => v.UtcTicks, v => new DateTimeOffset(v, TimeSpan.Zero));
    private static readonly Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTimeOffset?, long?> NullableTicks =
        new(v => v.HasValue ? v.Value.UtcTicks : null, v => v.HasValue ? new DateTimeOffset(v.Value, TimeSpan.Zero) : null);
}
