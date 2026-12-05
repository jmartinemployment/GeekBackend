using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Models.ContentCreator;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekRepository.Controllers.ContentCreator;

[ApiController]
[Route("repo/content-creator/clients")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public class GccClientsController : ControllerBase
{
    private readonly IGccClientRepository _repository;
    private readonly ILogger<GccClientsController> _logger;

    public GccClientsController(IGccClientRepository repository, ILogger<GccClientsController> logger)
    {
        _repository = repository;
        _logger = logger;
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<GccClientDto>> GetById(Guid id, CancellationToken ct)
    {
        var client = await _repository.GetByIdAsync(id, ct);
        if (client is null)
            return NotFound();

        return Ok(client);
    }

    /// <summary>
    /// The clients the viewer sees with this name (<see cref="IGccClientRepository.NamedAsync"/>): none, one, or more only when two
    /// writes raced. GeekAPI says which of those it is.
    /// </summary>
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<GccClientDto>>> Named(
        [FromQuery] string? name,
        [FromQuery] Guid viewer,
        [FromQuery(Name = "operator")] Guid? operatorUserId,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name))
            return BadRequest("name query parameter is required");
        if (viewer == Guid.Empty)
            return BadRequest("viewer is required: a person sees only their own clients.");

        return Ok(await _repository.NamedAsync(name, new GccViewer(viewer, operatorUserId), ct));
    }

    /// <summary>The clients the viewer sees. The "name" variant above is a lookup; this is the list.</summary>
    [HttpGet("all")]
    public async Task<ActionResult<IReadOnlyList<GccClientDto>>> List(
        [FromQuery] Guid viewer,
        [FromQuery(Name = "operator")] Guid? operatorUserId,
        CancellationToken ct)
    {
        if (viewer == Guid.Empty)
            return BadRequest("viewer is required: a person sees only their own clients.");

        return Ok(await _repository.ListAsync(new GccViewer(viewer, operatorUserId), ct));
    }

    /// <summary>
    /// A new client, owned by the viewer. 409 when the viewer already sees a client of that name: the operator would otherwise
    /// see two of one name, one ownerless and one their own, and a lookup by name could not say which was meant.
    /// </summary>
    [HttpPost]
    public async Task<ActionResult<GccClientDto>> Create(
        [FromBody] CreateGccClientCommand command,
        [FromQuery] Guid viewer,
        [FromQuery(Name = "operator")] Guid? operatorUserId,
        CancellationToken ct)
    {
        if (command is null)
            return BadRequest("Command is required");
        if (viewer == Guid.Empty)
            return BadRequest("viewer is required: a client is owned by the person who made it.");

        var invalid = Validate(
            command.Name,
            command.ContactName,
            command.ContactEmail,
            command.BillingEmail,
            command.PaymentTermsDays,
            command.Currency,
            command.Rate);
        if (invalid is not null) return BadRequest(invalid);

        if ((await _repository.NamedAsync(command.Name, new GccViewer(viewer, operatorUserId), ct)).Count > 0)
            return Conflict(NameTaken(command.Name));

        var client = await _repository.CreateAsync(command, viewer, ct);
        return CreatedAtAction(nameof(GetById), new { id = client.Id }, client);
    }

    /// <summary>The client's new details. 409 when the new name is another client's the viewer sees.</summary>
    [HttpPut("{id:guid}")]
    public async Task<ActionResult<GccClientDto>> Update(
        Guid id,
        [FromBody] UpdateGccClientCommand command,
        [FromQuery] Guid viewer,
        [FromQuery(Name = "operator")] Guid? operatorUserId,
        CancellationToken ct)
    {
        if (command is null)
            return BadRequest("Command is required");
        if (id != command.Id)
            return BadRequest("The id in the route and the body must match.");
        if (viewer == Guid.Empty)
            return BadRequest("viewer is required: a name is unique among the clients one person sees.");

        var invalid = Validate(
            command.Name,
            command.ContactName,
            command.ContactEmail,
            command.BillingEmail,
            command.PaymentTermsDays,
            command.Currency,
            command.Rate);
        if (invalid is not null) return BadRequest(invalid);

        if ((await _repository.NamedAsync(command.Name, new GccViewer(viewer, operatorUserId), ct)).Any(c => c.Id != id))
            return Conflict(NameTaken(command.Name));

        var client = await _repository.UpdateAsync(command, ct);
        if (client is null) return NotFound();
        return Ok(client);
    }

    private static string NameTaken(string name) =>
        $"You already have a client named \"{name.Trim()}\". Nothing was saved: give this one another name.";

    /// <summary>
    /// Delete a client.
    /// </summary>
    /// <remarks>
    /// A client with projects is refused by gcc_projects.client_id, which is RESTRICT. That comes
    /// back as a database error rather than a tidy message, and deliberately so: the alternative
    /// is deleting a client's projects — their time, deliverables and log — to make a delete
    /// button work.
    /// </remarks>
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        var deleted = await _repository.DeleteAsync(id, ct);
        return deleted ? NoContent() : NotFound();
    }

    /// <summary>
    /// The rules the database also enforces, said in a sentence.
    /// </summary>
    /// <remarks>
    /// Duplicated on purpose, and only in this direction: the CHECK constraints are the authority,
    /// and this exists so a caller gets "currency must be three uppercase letters" instead of a
    /// constraint-violation stack trace. Nothing passes here that the database would refuse.
    /// </remarks>
    private static string? Validate(
        string? name,
        string? contactName,
        string? contactEmail,
        string? billingEmail,
        int paymentTermsDays,
        string? currency,
        decimal? rate)
    {
        if (string.IsNullOrWhiteSpace(name)) return "name is required.";
        if (string.IsNullOrWhiteSpace(contactName)) return "contactName is required.";
        if (string.IsNullOrWhiteSpace(contactEmail)) return "contactEmail is required.";
        if (string.IsNullOrWhiteSpace(billingEmail))
            return "billingEmail is required — it is stored, never derived from the contact email.";
        if (paymentTermsDays < 0) return "paymentTermsDays cannot be negative.";
        if (string.IsNullOrWhiteSpace(currency)) return "currency is required.";

        var trimmed = currency.Trim();
        if (trimmed.Length != 3 || !trimmed.All(char.IsAsciiLetter))
            return "currency must be a three-letter ISO-4217 code.";

        if (rate is <= 0)
            return "rate must be greater than zero, or omitted — a rate of zero is an unfilled field.";

        return null;
    }
}
