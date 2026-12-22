using Microsoft.EntityFrameworkCore;
using SeatReservation.Api.Domain;

namespace SeatReservation.Api.Data;

public sealed class ReservationDbContext(DbContextOptions<ReservationDbContext> options) : DbContext(options)
{
    public const string ActiveSeatIndex = "ux_reservations_active_seat";
    public const string IdempotencyKeyIndex = "ux_idempotency_records_key";

    public DbSet<Trip> Trips => Set<Trip>();
    public DbSet<Seat> Seats => Set<Seat>();
    public DbSet<Reservation> Reservations => Set<Reservation>();
    public DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Trip>(trip =>
        {
            trip.ToTable("trips");
            trip.HasKey(t => t.Id);
            trip.Property(t => t.DepartureAt).HasColumnType("timestamptz");
            trip.HasIndex(t => new { t.Origin, t.Destination, t.DepartureAt });
        });

        modelBuilder.Entity<Seat>(seat =>
        {
            seat.ToTable("seats");
            seat.HasKey(s => s.Id);
            seat.HasOne(s => s.Trip).WithMany().HasForeignKey(s => s.TripId).OnDelete(DeleteBehavior.Restrict);
            seat.HasIndex(s => new { s.TripId, s.SeatNumber }).IsUnique();
        });

        modelBuilder.Entity<Reservation>(reservation =>
        {
            reservation.ToTable("reservations", table => table.HasCheckConstraint(
                "ck_reservations_status", "\"Status\" IN ('Held', 'Confirmed', 'Cancelled', 'Expired')"));
            reservation.HasKey(r => r.Id);
            reservation.HasOne<Seat>().WithMany().HasForeignKey(r => r.SeatId).OnDelete(DeleteBehavior.Restrict);
            reservation.Property(r => r.Status).HasConversion<string>().HasMaxLength(9);
            reservation.Property(r => r.CreatedAt).HasColumnType("timestamptz");
            reservation.Property(r => r.ExpiresAt).HasColumnType("timestamptz");
            reservation.Property(r => r.ConfirmedAt).HasColumnType("timestamptz");
            reservation.Property(r => r.CancelledAt).HasColumnType("timestamptz");
            reservation.HasIndex(r => r.SeatId, ActiveSeatIndex)
                .IsUnique().HasFilter("\"Status\" IN ('Held', 'Confirmed')");
            reservation.HasIndex(r => r.ExpiresAt).HasFilter("\"Status\" = 'Held'");
        });

        modelBuilder.Entity<IdempotencyRecord>(record =>
        {
            record.ToTable("idempotency_records");
            record.HasKey(r => r.Id);
            record.Property(r => r.Key).HasMaxLength(128).IsRequired();
            record.Property(r => r.CreatedAt).HasColumnType("timestamptz");
            record.HasOne(r => r.Reservation).WithMany().HasForeignKey(r => r.ReservationId)
                .OnDelete(DeleteBehavior.Restrict);
            record.HasIndex(r => r.Key).HasDatabaseName(IdempotencyKeyIndex).IsUnique();
        });
    }
}
