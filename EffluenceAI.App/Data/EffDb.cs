using EffluenceAI.App.Models;
using EffluenceAI.App.Utils;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using System.IO;

namespace EffluenceAI.App.Data
{
    public class EffDb : DbContext
    {
        public DbSet<Sensor> Sensors => Set<Sensor>();
        public DbSet<Reading> Readings => Set<Reading>();
        public DbSet<Prediction> Predictions => Set<Prediction>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            base.OnConfiguring(optionsBuilder);
            // Ensure app data folder exists
            Directory.CreateDirectory(Paths.AppData);

            // Build a safe SQLite connection string
            var csb = new SqliteConnectionStringBuilder
            {
                DataSource = Paths.DbFile,                 // e.g., %LOCALAPPDATA%\EffluenceAI\effluence.db
                Cache = SqliteCacheMode.Shared,       // safe for multiple contexts
                Mode = SqliteOpenMode.ReadWriteCreate
            };

            // You can also add: csb.ForeignKeys = true; (available on newer providers)
            // Journal/WAL can be set with PRAGMAs after first open, but this is good enough for now.
            optionsBuilder.UseSqlite(csb.ToString());
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            // Sensor name unique
            modelBuilder.Entity<Sensor>()
              .HasIndex(s => s.Name)
              .IsUnique();

            // Dedupe by (SensorId, TsUtc) — required for ON CONFLICT DO NOTHING bulk insert
            modelBuilder.Entity<Reading>()
              .HasIndex(r => new { r.SensorId, r.TsUtc })
              .IsUnique();

            // Keep DateTime as UTC consistently on hydration
            var utcConverter = new ValueConverter<DateTime, DateTime>(
                v => v, // to provider
                v => DateTime.SpecifyKind(v, DateTimeKind.Utc) // from provider
            );

            modelBuilder.Entity<Reading>()
              .Property(r => r.TsUtc)
              .HasConversion(utcConverter);
        }
    }
}
