using Microsoft.EntityFrameworkCore;

namespace ChatwootClassifier.Data;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<Conversation> Conversations => Set<Conversation>();
    public DbSet<Message> Messages => Set<Message>();
    public DbSet<Classification> Classifications => Set<Classification>();
    public DbSet<ExtractionRun> ExtractionRuns => Set<ExtractionRun>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<Conversation>(e =>
        {
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.Status).HasMaxLength(20);
            e.Property(x => x.ContactName).HasMaxLength(200);
            e.HasIndex(x => x.InboxId);
            e.HasIndex(x => x.CreatedAt);
        });

        model.Entity<Message>(e =>
        {
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.SenderType).HasMaxLength(30);
            e.Property(x => x.SenderName).HasMaxLength(200);
            e.HasOne(x => x.Conversation)
                .WithMany(c => c.Messages)
                .HasForeignKey(x => x.ConversationId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.ConversationId, x.CreatedAt });
        });

        model.Entity<Classification>(e =>
        {
            e.HasKey(x => x.ConversationId);
            e.HasOne(x => x.Conversation)
                .WithOne(c => c.Classification)
                .HasForeignKey<Classification>(x => x.ConversationId)
                .OnDelete(DeleteBehavior.Cascade);
            e.Property(x => x.Category).HasMaxLength(20);
            e.Property(x => x.Confidence).HasPrecision(3, 2);
            e.Property(x => x.Subject).HasMaxLength(Classification.SubjectMaxLength);
            e.Property(x => x.Status).HasMaxLength(20);
            e.Property(x => x.ErrorMessage).HasMaxLength(500);
            e.ToTable(t =>
            {
                t.HasCheckConstraint("ck_classifications_category",
                    $"category IS NULL OR category IN ({SqlList(Categories.All)})");
                t.HasCheckConstraint("ck_classifications_status",
                    $"status IN ({SqlList(ClassificationStatus.All)})");
                t.HasCheckConstraint("ck_classifications_confidence",
                    "confidence IS NULL OR (confidence >= 0 AND confidence <= 1)");
            });
        });

        model.Entity<ExtractionRun>();
    }

    private static string SqlList(IEnumerable<string> values) =>
        string.Join(", ", values.Select(v => $"'{v}'"));
}
