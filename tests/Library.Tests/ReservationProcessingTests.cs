using Library.Domain;
using Library.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Library.Tests;

public class ReservationProcessingTests
{
    private static LibraryDbContext CreateInMemoryDbContext()
    {
        var options = new DbContextOptionsBuilder<LibraryDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        return new LibraryDbContext(options);
    }

    private static ReservationService CreateService(LibraryDbContext db) =>
        new(db, NullLogger<ReservationService>.Instance);

    [Fact]
    public async Task ProcessReservation_WhenBookAvailable_ShouldReserveAndDecreaseCopies()
    {
        using var db = CreateInMemoryDbContext();
        var service = CreateService(db);

        var book = new Book
        {
            Id = Guid.NewGuid(),
            Title = "Designing Data-Intensive Applications",
            Author = "Martin Kleppmann",
            ISBN = "978-1449373320",
            TotalCopies = 2,
            AvailableCopies = 2
        };
        var user = new User
        {
            Id = Guid.NewGuid(),
            FullName = "Nguyễn Văn An",
            Email = "an.nguyen@library.edu.vn"
        };
        var reservation = new Reservation
        {
            Id = Guid.NewGuid(),
            BookId = book.Id,
            UserId = user.Id,
            Status = ReservationStatus.Pending
        };

        db.Books.Add(book);
        db.Users.Add(user);
        db.Reservations.Add(reservation);
        await db.SaveChangesAsync();

        var msg = new ReservationRequestedMessage
        {
            ReservationId = reservation.Id,
            BookId = book.Id,
            UserId = user.Id,
            RequestedAt = reservation.CreatedAt,
            CorrelationId = "corr-001"
        };

        var result = await service.ProcessReservationAsync(msg, "corr-001");

        Assert.Equal(ReservationProcessOutcome.Approved, result.Outcome);
        Assert.Equal(1, result.AvailableCopies);

        var updatedReservation = await db.Reservations.FindAsync(reservation.Id);
        var updatedBook = await db.Books.FindAsync(book.Id);
        Assert.NotNull(updatedReservation);
        Assert.NotNull(updatedBook);
        Assert.Equal(ReservationStatus.Reserved, updatedReservation.Status);
        Assert.Equal("corr-001", updatedReservation.CorrelationId);
        Assert.NotNull(updatedReservation.ProcessedAt);
        Assert.Equal(1, updatedBook.AvailableCopies);
    }

    [Fact]
    public async Task ProcessReservation_WhenBookOutOfStock_ShouldRejectReservation()
    {
        using var db = CreateInMemoryDbContext();
        var service = CreateService(db);

        var book = new Book
        {
            Id = Guid.NewGuid(),
            Title = "Clean Architecture",
            Author = "Robert C. Martin",
            ISBN = "978-0134494166",
            TotalCopies = 1,
            AvailableCopies = 0
        };
        var user = new User
        {
            Id = Guid.NewGuid(),
            FullName = "Trần Thị Bình",
            Email = "binh.tran@library.edu.vn"
        };
        var reservation = new Reservation
        {
            Id = Guid.NewGuid(),
            BookId = book.Id,
            UserId = user.Id,
            Status = ReservationStatus.Pending
        };

        db.Books.Add(book);
        db.Users.Add(user);
        db.Reservations.Add(reservation);
        await db.SaveChangesAsync();

        var result = await service.ProcessReservationAsync(
            new ReservationRequestedMessage
            {
                ReservationId = reservation.Id,
                BookId = book.Id,
                UserId = user.Id,
                RequestedAt = DateTime.UtcNow
            },
            "corr-out-of-stock");

        Assert.Equal(ReservationProcessOutcome.Rejected, result.Outcome);
        Assert.Equal(0, result.AvailableCopies);

        var updatedReservation = await db.Reservations.FindAsync(reservation.Id);
        Assert.NotNull(updatedReservation);
        Assert.Equal(ReservationStatus.Rejected, updatedReservation.Status);
    }

    [Fact]
    public async Task ProcessReservation_WhenReservationNotFound_ShouldReturnNotFound()
    {
        using var db = CreateInMemoryDbContext();
        var service = CreateService(db);

        var result = await service.ProcessReservationAsync(
            new ReservationRequestedMessage
            {
                ReservationId = Guid.NewGuid(),
                BookId = Guid.NewGuid(),
                UserId = Guid.NewGuid(),
                RequestedAt = DateTime.UtcNow
            },
            "corr-missing");

        Assert.Equal(ReservationProcessOutcome.NotFound, result.Outcome);
        Assert.Null(result.Reservation);
    }

    [Fact]
    public async Task ProcessReservation_Idempotency_DuplicateMessageShouldNotDeductTwice()
    {
        using var db = CreateInMemoryDbContext();
        var service = CreateService(db);

        var book = new Book
        {
            Id = Guid.NewGuid(),
            Title = "Enterprise Integration Patterns",
            Author = "Gregor Hohpe",
            TotalCopies = 2,
            AvailableCopies = 2
        };
        var user = new User { Id = Guid.NewGuid(), FullName = "Lê Hoàng Cường" };
        var reservation = new Reservation
        {
            Id = Guid.NewGuid(),
            BookId = book.Id,
            UserId = user.Id,
            Status = ReservationStatus.Pending
        };

        db.Books.Add(book);
        db.Users.Add(user);
        db.Reservations.Add(reservation);
        await db.SaveChangesAsync();

        var msg = new ReservationRequestedMessage
        {
            ReservationId = reservation.Id,
            BookId = book.Id,
            UserId = user.Id,
            RequestedAt = DateTime.UtcNow
        };

        var firstResult = await service.ProcessReservationAsync(msg, "corr-dup");
        var secondResult = await service.ProcessReservationAsync(msg, "corr-dup");

        Assert.Equal(ReservationProcessOutcome.Approved, firstResult.Outcome);
        Assert.Equal(ReservationProcessOutcome.AlreadyProcessed, secondResult.Outcome);

        var currentBook = await db.Books.FindAsync(book.Id);
        Assert.NotNull(currentBook);
        Assert.Equal(1, currentBook.AvailableCopies);
    }

    [Fact]
    public async Task UpdateStatus_FromReservedToBorrowed_ShouldSucceed()
    {
        using var db = CreateInMemoryDbContext();
        var service = CreateService(db);

        var book = new Book { Id = Guid.NewGuid(), Title = "Book A", TotalCopies = 2, AvailableCopies = 1 };
        var user = new User { Id = Guid.NewGuid(), FullName = "Reader A" };
        var reservation = new Reservation
        {
            Id = Guid.NewGuid(),
            BookId = book.Id,
            UserId = user.Id,
            Status = ReservationStatus.Reserved
        };

        db.Books.Add(book);
        db.Users.Add(user);
        db.Reservations.Add(reservation);
        await db.SaveChangesAsync();

        var update = await service.UpdateStatusAsync(reservation.Id, ReservationStatus.Borrowed);

        Assert.True(update.Success);
        Assert.Equal(ReservationStatus.Borrowed, update.Reservation?.Status);
        Assert.NotNull(update.Reservation?.BorrowedAt);
    }

    [Fact]
    public async Task UpdateStatus_FromBorrowedToReturned_ShouldRestoreAvailableCopiesUpToTotal()
    {
        using var db = CreateInMemoryDbContext();
        var service = CreateService(db);

        var book = new Book
        {
            Id = Guid.NewGuid(),
            Title = "Distributed Systems",
            TotalCopies = 3,
            AvailableCopies = 2
        };
        var user = new User { Id = Guid.NewGuid(), FullName = "Reader B" };
        var reservation = new Reservation
        {
            Id = Guid.NewGuid(),
            BookId = book.Id,
            UserId = user.Id,
            Status = ReservationStatus.Borrowed,
            BorrowedAt = DateTime.UtcNow.AddDays(-1)
        };

        db.Books.Add(book);
        db.Users.Add(user);
        db.Reservations.Add(reservation);
        await db.SaveChangesAsync();

        var update = await service.UpdateStatusAsync(reservation.Id, ReservationStatus.Returned);

        Assert.True(update.Success);
        Assert.Equal(3, update.AvailableCopies);
        Assert.Equal(ReservationStatus.Returned, update.Reservation?.Status);
        Assert.NotNull(update.Reservation?.ReturnedAt);
    }

    [Fact]
    public async Task UpdateStatus_InvalidTransitions_ShouldReturnFailure()
    {
        using var db = CreateInMemoryDbContext();
        var service = CreateService(db);

        var book = new Book { Id = Guid.NewGuid(), Title = "Book C", TotalCopies = 1, AvailableCopies = 1 };
        var user = new User { Id = Guid.NewGuid(), FullName = "Reader C" };
        var reservation = new Reservation
        {
            Id = Guid.NewGuid(),
            BookId = book.Id,
            UserId = user.Id,
            Status = ReservationStatus.Pending
        };

        db.Books.Add(book);
        db.Users.Add(user);
        db.Reservations.Add(reservation);
        await db.SaveChangesAsync();

        var pendingToBorrowed = await service.UpdateStatusAsync(reservation.Id, ReservationStatus.Borrowed);
        var pendingToReturned = await service.UpdateStatusAsync(reservation.Id, ReservationStatus.Returned);
        var invalidTarget = await service.UpdateStatusAsync(reservation.Id, ReservationStatus.Reserved);
        var notFound = await service.UpdateStatusAsync(Guid.NewGuid(), ReservationStatus.Borrowed);

        Assert.False(pendingToBorrowed.Success);
        Assert.False(pendingToBorrowed.NotFound);
        Assert.False(pendingToReturned.Success);
        Assert.False(invalidTarget.Success);
        Assert.True(notFound.NotFound);
        Assert.Equal(ReservationStatus.Pending, reservation.Status);
    }

    [Fact]
    public async Task CancelReservation_WhenPending_ShouldMarkRejectedWithoutChangingStock()
    {
        using var db = CreateInMemoryDbContext();
        var service = CreateService(db);

        var book = new Book { Id = Guid.NewGuid(), Title = "Book Pending", TotalCopies = 2, AvailableCopies = 2 };
        var user = new User { Id = Guid.NewGuid(), FullName = "Reader P" };
        var reservation = new Reservation
        {
            Id = Guid.NewGuid(),
            BookId = book.Id,
            UserId = user.Id,
            Status = ReservationStatus.Pending
        };

        db.Books.Add(book);
        db.Users.Add(user);
        db.Reservations.Add(reservation);
        await db.SaveChangesAsync();

        var cancel = await service.CancelReservationAsync(reservation.Id, "Bạn đọc hủy phiếu chờ.");

        Assert.True(cancel.Success);
        Assert.Equal(2, cancel.AvailableCopies);
        Assert.Equal(ReservationStatus.Rejected, cancel.Reservation?.Status);
    }

    [Fact]
    public async Task CancelReservation_WhenReserved_ShouldRestoreAvailableCopyAndMarkRejected()
    {
        using var db = CreateInMemoryDbContext();
        var service = CreateService(db);

        var book = new Book { Id = Guid.NewGuid(), Title = "Book D", TotalCopies = 1, AvailableCopies = 0 };
        var user = new User { Id = Guid.NewGuid(), FullName = "Reader D" };
        var reservation = new Reservation
        {
            Id = Guid.NewGuid(),
            BookId = book.Id,
            UserId = user.Id,
            Status = ReservationStatus.Reserved
        };

        db.Books.Add(book);
        db.Users.Add(user);
        db.Reservations.Add(reservation);
        await db.SaveChangesAsync();

        var cancel = await service.CancelReservationAsync(reservation.Id, "Bạn đọc hủy đặt trước.");

        Assert.True(cancel.Success);
        Assert.Equal(1, cancel.AvailableCopies);
        Assert.Equal(ReservationStatus.Rejected, cancel.Reservation?.Status);
    }

    [Fact]
    public async Task CancelReservation_WhenBorrowedOrNotFound_ShouldFailSafely()
    {
        using var db = CreateInMemoryDbContext();
        var service = CreateService(db);

        var book = new Book { Id = Guid.NewGuid(), Title = "Book Borrowed", TotalCopies = 1, AvailableCopies = 0 };
        var user = new User { Id = Guid.NewGuid(), FullName = "Reader E" };
        var reservation = new Reservation
        {
            Id = Guid.NewGuid(),
            BookId = book.Id,
            UserId = user.Id,
            Status = ReservationStatus.Borrowed
        };

        db.Books.Add(book);
        db.Users.Add(user);
        db.Reservations.Add(reservation);
        await db.SaveChangesAsync();

        var cancelBorrowed = await service.CancelReservationAsync(reservation.Id);
        var cancelMissing = await service.CancelReservationAsync(Guid.NewGuid());

        Assert.False(cancelBorrowed.Success);
        Assert.False(cancelBorrowed.NotFound);
        Assert.Equal(0, book.AvailableCopies);
        Assert.True(cancelMissing.NotFound);
    }

    [Fact]
    public async Task ProcessReservation_AndLifecycle_ShouldWriteStructuredAuditLogs()
    {
        using var db = CreateInMemoryDbContext();
        var service = CreateService(db);

        var book = new Book
        {
            Id = Guid.NewGuid(),
            Title = "Audit Trail Verification Book",
            TotalCopies = 2,
            AvailableCopies = 2
        };
        var user = new User { Id = Guid.NewGuid(), FullName = "Nguyễn Văn An" };
        var reservation = new Reservation
        {
            Id = Guid.NewGuid(),
            BookId = book.Id,
            UserId = user.Id,
            Status = ReservationStatus.Pending
        };

        db.Books.Add(book);
        db.Users.Add(user);
        db.Reservations.Add(reservation);
        await db.SaveChangesAsync();

        var msg = new ReservationRequestedMessage
        {
            ReservationId = reservation.Id,
            BookId = book.Id,
            UserId = user.Id,
            RequestedAt = DateTime.UtcNow
        };

        await service.ProcessReservationAsync(msg, "trace-audit-01");
        await service.ProcessReservationAsync(msg, "trace-audit-01");
        await service.UpdateStatusAsync(reservation.Id, ReservationStatus.Borrowed);
        await service.UpdateStatusAsync(reservation.Id, ReservationStatus.Returned);

        var events = await db.AuditLogs
            .OrderBy(a => a.CreatedAt)
            .Select(a => a.EventType)
            .ToListAsync();

        Assert.Contains("WorkerApproved", events);
        Assert.Contains("IdempotentSkipped", events);
        Assert.Contains("BookBorrowed", events);
        Assert.Contains("BookReturned", events);
    }
}
