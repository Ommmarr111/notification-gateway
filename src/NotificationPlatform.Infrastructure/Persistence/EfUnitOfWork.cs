using Microsoft.EntityFrameworkCore;
using Npgsql;
using NotificationPlatform.Application.Abstractions;

namespace NotificationPlatform.Infrastructure.Persistence;

/// <summary>Commits the DbContext and translates provider exceptions into Application exceptions.</summary>
internal sealed class EfUnitOfWork(NotificationDbContext db) : IUnitOfWork
{
    public async Task SaveChangesAsync(CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            db.ChangeTracker.Clear();
            throw new ConcurrencyConflictException(ex);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
        } pg)
        {
            // Leave the context usable for the caller's follow-up read.
            db.ChangeTracker.Clear();
            throw new UniqueConstraintViolationException(pg.ConstraintName, ex);
        }
    }
}
