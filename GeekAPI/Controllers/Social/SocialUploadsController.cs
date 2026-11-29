using GeekAPI.Auth;
using GeekAPI.Services.Social.Media;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekApplication.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Social;

/// <summary>
/// A picture or video sent from the person's computer, in pieces (docs/GEEK-SOCIAL-API.md, "Files from your computer").
/// <c>POST</c> starts an upload and answers its id; each <c>PUT</c> carries the next piece as raw bytes at the byte where
/// the last one ended. The finished upload's id goes in a post as <c>mediaUploadId</c>. The file is GeekAPI's for an hour
/// and then deleted (<see cref="SocialUploads"/>). Another tenant's upload answers exactly as one that does not exist.
/// </summary>
[ApiController]
[Route("api/social/uploads")]
[Authorize(Policy = GeekSocialAuthConstants.ManagePolicy)]
public sealed class SocialUploadsController(ISocialStore store, SocialUploads uploads) : ControllerBase
{
    public sealed class StartBody
    {
        /// <summary><c>picture</c> or <c>video</c>.</summary>
        public string? Kind { get; set; }

        /// <summary>The file's type: <c>image/jpeg</c>, <c>image/png</c>, <c>image/gif</c> or <c>video/mp4</c>.</summary>
        public string? ContentType { get; set; }

        /// <summary>The file's size in bytes.</summary>
        public long Length { get; set; }
    }

    /// <summary>Starts an upload. Answers <c>{ uploadId, kind, length, maxPartBytes, expiresAt }</c>.</summary>
    [HttpPost]
    public async Task<IActionResult> Start([FromBody] StartBody body, CancellationToken ct)
    {
        var (tenantId, refusal) = await SocialController.ResolveTenantAsync(this, store, ct);
        if (refusal is not null) return refusal;

        return Answer(uploads.Start(tenantId, body.Kind, body.ContentType, body.Length));
    }

    /// <summary>
    /// Writes the next piece, sent as the raw request body, at <c>offset</c>. Answers
    /// <c>{ uploadId, received, length, complete }</c>. A piece that does not start where the last one ended is refused 409
    /// and nothing is written.
    /// </summary>
    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Append(Guid id, [FromQuery] long? offset, CancellationToken ct)
    {
        var (tenantId, refusal) = await SocialController.ResolveTenantAsync(this, store, ct);
        if (refusal is not null) return refusal;

        if (offset is not { } at || at < 0)
            return SocialController.Refuse(this, "A piece names the byte it starts at, as offset.", SocialFailureCodes.InvalidRequest);

        return Answer(await uploads.AppendAsync(tenantId, id, at, Request.Body, ct));
    }

    private IActionResult Answer<T>(Result<T> result) =>
        result.IsSuccess ? Ok(result.Value) : SocialController.Refuse(this, result.Error!, result.ErrorCode);
}
