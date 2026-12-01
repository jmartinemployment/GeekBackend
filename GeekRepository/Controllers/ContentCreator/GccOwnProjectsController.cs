using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Models.ContentCreator;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekRepository.Controllers.ContentCreator;

/// <summary>
/// One person's own projects, for a caller that may not read every project. The person is the token subject
/// GeekAPI validated; this tier cannot verify a user token and answers for the person it is told.
/// </summary>
[ApiController]
[Route("repo/content-creator/own-projects/{userId:guid}")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class GccOwnProjectsController(IGccOwnProjectRepository repository) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<GccOwnProjectDto>>> List(Guid userId, CancellationToken ct) =>
        Ok(await repository.ListAsync(userId.ToString("D"), ct));

    [HttpGet("{projectId:guid}")]
    public async Task<ActionResult<GccProjectDto>> Get(Guid userId, Guid projectId, CancellationToken ct) =>
        await repository.GetAsync(projectId, userId.ToString("D"), ct) is { } project ? Ok(project) : NotFound();
}
