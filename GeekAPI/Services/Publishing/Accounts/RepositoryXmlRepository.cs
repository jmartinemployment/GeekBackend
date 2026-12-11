using System.Xml.Linq;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.Publishing;
using Microsoft.AspNetCore.DataProtection.Repositories;

namespace GeekAPI.Services.Publishing.Accounts;

/// <summary>
/// ASP.NET Core Data Protection key ring persisted through GeekRepository (<c>geek_publishing.data_protection_keys</c>)
/// so OAuth state and protected payloads survive Railway deploys and restarts without GeekAPI touching Postgres directly.
/// </summary>
public interface IRepositoryXmlRepository : IXmlRepository;

/// <summary>
/// Reads and stores ASP.NET Core Data Protection key XML elements via <see cref="IDataProtectionKeyStore"/>.
/// Fails closed: a store outage or unreadable XML raises <see cref="InvalidOperationException"/> rather than silently
/// returning an empty key ring or pretending a key was persisted.
/// </summary>
public sealed class RepositoryXmlRepository(
    IServiceScopeFactory scopes,
    ILogger<RepositoryXmlRepository> logger) : IRepositoryXmlRepository
{
    public IReadOnlyCollection<XElement> GetAllElements()
    {
        var result = Task.Run(async () =>
        {
            await using var scope = scopes.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IDataProtectionKeyStore>();
            return await store.ListAsync(CancellationToken.None).ConfigureAwait(false);
        }).GetAwaiter().GetResult();

        if (!result.IsSuccess)
        {
            logger.LogError("Data Protection keys could not be loaded from GeekRepository ({Code}): {Error}", result.ErrorCode, result.Error);
            throw new InvalidOperationException($"Data Protection keys could not be loaded from GeekRepository: {result.Error}");
        }

        var elements = new List<XElement>(result.Value!.Count);
        foreach (var record in result.Value)
        {
            elements.Add(XElement.Parse(record.Xml, LoadOptions.PreserveWhitespace));
        }

        return elements.AsReadOnly();
    }

    public void StoreElement(XElement element, string friendlyName)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (string.IsNullOrWhiteSpace(friendlyName))
            throw new ArgumentException("A Data Protection key friendly name is required.", nameof(friendlyName));

        var xml = element.ToString(SaveOptions.DisableFormatting);
        var result = Task.Run(async () =>
        {
            await using var scope = scopes.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IDataProtectionKeyStore>();
            return await store.StoreAsync(new StoreDataProtectionKeyCommand(friendlyName, xml), CancellationToken.None).ConfigureAwait(false);
        }).GetAwaiter().GetResult();

        if (!result.IsSuccess)
        {
            logger.LogError("Data Protection key {FriendlyName} could not be persisted to GeekRepository ({Code}): {Error}", friendlyName, result.ErrorCode, result.Error);
            throw new InvalidOperationException($"Data Protection key could not be persisted to GeekRepository: {result.Error}");
        }
    }
}
