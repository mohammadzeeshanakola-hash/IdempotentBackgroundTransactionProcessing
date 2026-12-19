using IdempotentBackgroundTransactionProcessing.Models;
using Microsoft.EntityFrameworkCore;

namespace IdempotentBackgroundTransactionProcessing.Data;

public sealed class ApplicationDbContext(DbContextOptions<ApplicationDbContext> options) : DbContext(options)
{
    public DbSet<Transaction> Transactions => Set<Transaction>();
    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<LedgerEntry> LedgerEntries => Set<LedgerEntry>();
    public DbSet<DuplicateRequest> DuplicateRequests => Set<DuplicateRequest>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Transaction>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.HasIndex(x => x.TransactionId).IsUnique();
            entity.HasIndex(x => x.RequestId).IsUnique();
            entity.HasIndex(x => new { x.AccountId, x.SequenceNumber }).IsUnique();
            entity.HasIndex(x => new { x.Status, x.NextAttemptAt, x.CreatedAt });
            entity.Property(x => x.Amount).HasPrecision(18, 2);
            entity.Property(x => x.TransactionType).HasConversion<string>();
            entity.Property(x => x.Status).HasConversion<string>();
            entity.Property(x => x.Currency).HasMaxLength(3);
            entity.Property(x => x.CreatedAt).HasConversion(new Microsoft.EntityFrameworkCore.Storage.ValueConversion.DateTimeOffsetToBinaryConverter());
            entity.Property(x => x.ProcessedAt).HasConversion(new Microsoft.EntityFrameworkCore.Storage.ValueConversion.DateTimeOffsetToBinaryConverter());
            entity.Property(x => x.NextAttemptAt).HasConversion(new Microsoft.EntityFrameworkCore.Storage.ValueConversion.DateTimeOffsetToBinaryConverter());
        });

        modelBuilder.Entity<Account>(entity =>
        {
            entity.HasKey(x => x.AccountId);
            entity.Property(x => x.Balance).HasPrecision(18, 2);
            entity.Property(x => x.Currency).HasMaxLength(3);
        });

        modelBuilder.Entity<LedgerEntry>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.HasIndex(x => x.TransactionId).IsUnique();
            entity.Property(x => x.Amount).HasPrecision(18, 2);
            entity.Property(x => x.CreatedAt).HasConversion(new Microsoft.EntityFrameworkCore.Storage.ValueConversion.DateTimeOffsetToBinaryConverter());
        });

        modelBuilder.Entity<Transaction>()
            .HasIndex(x => x.OriginalTransactionId)
            .IsUnique()
            .HasFilter("\"OriginalTransactionId\" IS NOT NULL AND \"Status\" = 'PROCESSED'");

        modelBuilder.Entity<DuplicateRequest>(entity =>
        {
            entity.HasIndex(x => x.DetectedAt);
            entity.Property(x => x.DetectedAt).HasConversion(new Microsoft.EntityFrameworkCore.Storage.ValueConversion.DateTimeOffsetToBinaryConverter());
        });
    }
}
