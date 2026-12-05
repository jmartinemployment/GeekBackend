using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Models.ContentCreator;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekRepository.Controllers.ContentCreator;

/// <summary>
/// The projects a person sees (<see cref="GccViewer"/>). The person is the token subject GeekAPI validated and the operator is
/// the setting GeekAPI holds; this tier cannot verify a user token and answers for the person it is told.
/// </summary>
[ApiController]
[Route("repo/content-creator/own-projects/{userId:guid}")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class GccOwnProjectsController(IGccOwnProjectRepository repository) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<GccOwnProjectDto>>> List(
        Guid userId, [FromQuery(Name = "operator")] Guid? operatorUserId, CancellationToken ct) =>
        Ok(await repository.ListAsync(new GccViewer(userId, operatorUserId), ct));

    [HttpGet("{projectId:guid}")]
    public async Task<ActionResult<GccProjectDto>> Get(
        Guid userId, Guid projectId, [FromQuery(Name = "operator")] Guid? operatorUserId, CancellationToken ct) =>
        await repository.GetAsync(projectId, new GccViewer(userId, operatorUserId), ct) is { } project ? Ok(project) : NotFound();
}

/// <summary>
/// Whether a person sees one client, project, create, page or version (<see cref="IGccTenancy"/>): 204 when they do, 404 when
/// there is no such thing or it is under a client they do not see. GeekAPI asks before every Content Creator route that names one.
/// </summary>
[ApiController]
[Route("repo/content-creator/viewers/{userId:guid}")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class GccViewersController(IGccTenancy tenancy) : ControllerBase
{
    [HttpGet("sees/{held}/{id:guid}")]
    public async Task<IActionResult> Sees(
        Guid userId, GccHeld held, Guid id, [FromQuery(Name = "operator")] Guid? operatorUserId, CancellationToken ct)
    {
        if (!Enum.IsDefined(held)) return BadRequest("Content Creator holds no such thing.");
        return await tenancy.SeesAsync(new GccViewer(userId, operatorUserId), held, id, ct) ? NoContent() : NotFound();
    }
}
