using System.Globalization;
using GeekApplication.Models.Social;
using GeekApplication.Results;
using Microsoft.Extensions.Logging;

namespace GeekAPI.Services.Social.Media;

/// <summary>What starting an upload answers: the id to send the pieces to and to post with, and when the file is deleted.</summary>
public sealed record SocialUploadTicket(Guid UploadId, string Kind, long Length, int MaxPartBytes, DateTimeOffset ExpiresAt);

/// <summary>How much of an upload has arrived. <see cref="Complete"/> is true once every byte has.</summary>
public sealed record SocialUploadProgress(Guid UploadId, long Received, long Length, bool Complete);

/// <summary>
/// Pictures and videos a person chose from their computer, held only long enough to be posted. The browser cannot send a
/// large file to GeekSocial in one request (Vercel stops a request body at 4.5 MB), so the app sends it in pieces, each
/// at the byte where the last one ended. GeekAPI writes the pieces to one file on its own disk and nowhere else: no storage
/// service, nothing kept. Every file is deleted one hour after its upload started, posted or not, by a single timer of its
/// own, and every file left by an earlier run is deleted when GeekAPI starts.
/// </summary>
/// <remarks>
/// <para>Checked before anything is kept: the kind (picture or video), the stated type and size against the network's
/// rules (<see cref="MediaRules"/>), and the first bytes against the stated type, so a file that is not the JPG, PNG, GIF
/// or MP4 it claims is refused and deleted. Each tenant may hold <see cref="MaxUploadsPerTenant"/> files at once, and all
/// tenants together <see cref="MaxHeldBytes"/>, so one person cannot fill the disk.</para>
/// <para>Known limits, stated rather than hidden: the file lives on one GeekAPI container's disk, so every piece and the
/// post must reach the same container (GeekAPI runs as one). A redeploy deletes files that were not yet posted, and the
/// person chooses the file again. How much disk Railway gives the container is not stated here because it was not
/// checked.</para>
/// </remarks>
public sealed class SocialUploads : IDisposable
{
    /// <summary>How long a file is kept from the moment its upload starts.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);

    /// <summary>The most one piece may carry. The app sends 4 MB, under Vercel's 4.5 MB request limit.</summary>
    public const int MaxPartBytes = 8 * 1024 * 1024;

    /// <summary>How many files one tenant may hold at once.</summary>
    public const int MaxUploadsPerTenant = 3;

    /// <summary>How many bytes all tenants' files may come to at once, counted from their stated sizes.</summary>
    public const long MaxHeldBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>What is said when a file is not held: never sent, deleted after its hour, or refused.</summary>
    public const string Gone =
        "The file chosen from your computer is no longer held: GeekSocial keeps one for an hour after it is chosen. Choose it again.";

    private readonly TimeProvider _clock;
    private readonly ILogger<SocialUploads> _log;
    private readonly string _directory;
    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, Upload> _uploads = new();

    /// <param name="directory">The folder the files are written to. Every file already in it is deleted.</param>
    public SocialUploads(TimeProvider clock, ILogger<SocialUploads> log, string directory)
    {
        _clock = clock;
        _log = log;
        _directory = directory;

        if (Directory.Exists(directory))
        {
            var left = 0;
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                File.Delete(file);
                left++;
            }

            if (left > 0)
                _log.LogWarning("Deleted {Count} uploaded file(s) an earlier run of GeekAPI left behind.", left);
        }

        Directory.CreateDirectory(directory);
    }

    /// <summary>
    /// Starts an upload of <paramref name="length"/> bytes of <paramref name="contentType"/>. Nothing is written yet; the
    /// file is deleted <see cref="Lifetime"/> from now whatever happens.
    /// </summary>
    public Result<SocialUploadTicket> Start(Guid tenantId, string? kind, string? contentType, long length)
    {
        var rules = RulesFor(kind);
        if (rules is null)
            return Result<SocialUploadTicket>.Failure("An upload is a picture or a video.", SocialFailureCodes.InvalidRequest);

        var type = contentType?.Split(';')[0].Trim().ToLowerInvariant();
        if (type is null || !rules.ContentTypes.Contains(type))
            return Result<SocialUploadTicket>.Failure(
                $"A {rules.What} from your computer must be {Types(rules)}; this file is {(string.IsNullOrWhiteSpace(contentType) ? "of no stated type" : contentType.Trim())}.",
                SocialFailureCodes.InvalidRequest);

        if (length < rules.MinBytes || length > rules.MaxBytes)
            return Result<SocialUploadTicket>.Failure(
                $"A {rules.What} must be between {Size(rules.MinBytes)} and {Size(rules.MaxBytes)}; this file is {Size(length)}.",
                SocialFailureCodes.InvalidRequest);

        var id = Guid.NewGuid();
        var path = Path.Combine(_directory, id.ToString("N"));
        var expiresAt = _clock.GetUtcNow() + Lifetime;

        lock (_lock)
        {
            if (_uploads.Values.Count(u => u.TenantId == tenantId) >= MaxUploadsPerTenant)
                return Result<SocialUploadTicket>.Failure(
                    $"GeekSocial is already holding {MaxUploadsPerTenant} files from your computer for you, and each is deleted an hour after it was chosen. Post with one of them, or try again when one has been deleted.",
                    SocialFailureCodes.RateLimited);

            if (_uploads.Values.Sum(u => u.Length) + length > MaxHeldBytes)
                return Result<SocialUploadTicket>.Failure(
                    "GeekSocial is holding as many files as it has room for right now. Try again in a few minutes.",
                    SocialFailureCodes.RateLimited);

            try
            {
                using (new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                }
            }
            catch (IOException ex)
            {
                _log.LogError(ex, "Could not create the file for upload {UploadId}.", id);
                return Result<SocialUploadTicket>.Failure(
                    "GeekSocial could not make room for the file, so nothing was kept. Try again.", SocialFailureCodes.StoreUnavailable);
            }

            var upload = new Upload(id, tenantId, rules, type, length, path, expiresAt);
            _uploads[id] = upload;
            upload.Expiry = _clock.CreateTimer(static state => ((ExpiryState)state!).Owner.Expire(((ExpiryState)state).Id),
                new ExpiryState(this, id), Lifetime, Timeout.InfiniteTimeSpan);
        }

        return Result<SocialUploadTicket>.Success(new SocialUploadTicket(id, rules.What, length, MaxPartBytes, expiresAt));
    }

    /// <summary>
    /// Writes the piece in <paramref name="body"/> at <paramref name="offset"/>, which must be where the last piece ended.
    /// The first piece is checked against the stated type; a file that is not what it claims, or a piece that runs past
    /// the stated size, ends the upload and deletes what had arrived.
    /// </summary>
    public async Task<Result<SocialUploadProgress>> AppendAsync(Guid tenantId, Guid uploadId, long offset, Stream body, CancellationToken ct)
    {
        var upload = Find(tenantId, uploadId);
        if (upload is null)
            return Result<SocialUploadProgress>.Failure(Gone, SocialFailureCodes.NotFound);

        await upload.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Find(tenantId, uploadId) is null)
                return Result<SocialUploadProgress>.Failure(Gone, SocialFailureCodes.NotFound);

            var received = Volatile.Read(ref upload.Received);
            if (received == upload.Length)
                return Result<SocialUploadProgress>.Failure("Every byte of the file has already arrived.", SocialFailureCodes.Conflict);
            if (offset != received)
                return Result<SocialUploadProgress>.Failure(
                    $"GeekSocial expected the piece that starts at byte {received.ToString(CultureInfo.InvariantCulture)}, not {offset.ToString(CultureInfo.InvariantCulture)}.",
                    SocialFailureCodes.Conflict);

            var room = Math.Min(MaxPartBytes, upload.Length - received);
            long written;
            try
            {
                await using var file = new FileStream(upload.Path, FileMode.Open, FileAccess.Write, FileShare.Read | FileShare.Delete, 81920, useAsync: true);
                file.Position = offset;
                written = await CopyAtMostAsync(body, file, room, ct).ConfigureAwait(false);
            }
            catch (IOException ex) when (ex is not FileNotFoundException)
            {
                _log.LogError(ex, "Could not write a piece of upload {UploadId}.", uploadId);
                Remove(uploadId);
                return Result<SocialUploadProgress>.Failure(
                    "GeekSocial could not write the file, so what had arrived was deleted. Choose the file again.", SocialFailureCodes.StoreUnavailable);
            }
            catch (FileNotFoundException)
            {
                return Result<SocialUploadProgress>.Failure(Gone, SocialFailureCodes.NotFound);
            }

            if (written < 0)
            {
                Remove(uploadId);
                return Result<SocialUploadProgress>.Failure(
                    $"A piece carried more than {(room == MaxPartBytes ? Size(MaxPartBytes) : "the rest of the file's stated size")}, so the upload was ended and what had arrived was deleted. Choose the file again.",
                    SocialFailureCodes.InvalidRequest);
            }

            if (written == 0)
                return Result<SocialUploadProgress>.Failure("The piece carried no bytes.", SocialFailureCodes.InvalidRequest);

            if (offset == 0 && !await StartsAsStatedAsync(upload, written, ct).ConfigureAwait(false))
            {
                Remove(uploadId);
                return Result<SocialUploadProgress>.Failure(
                    $"The file is not {Article(upload.ContentType)} as its type says, so nothing was kept. Choose {Types(upload.Rules)} file.",
                    SocialFailureCodes.InvalidRequest);
            }

            var now = received + written;
            Volatile.Write(ref upload.Received, now);
            return Result<SocialUploadProgress>.Success(new SocialUploadProgress(uploadId, now, upload.Length, now == upload.Length));
        }
        finally
        {
            upload.Gate.Release();
        }
    }

    /// <summary>
    /// The whole file, to post, when it is the tenant's, has fully arrived and is the kind of file the post needs. It is
    /// not deleted when the returned copy is disposed: it stays until its hour is up, so a post that failed can be tried
    /// again and another account can post it.
    /// </summary>
    public Result<FetchedMedia> Open(Guid tenantId, Guid uploadId, MediaRules rules)
    {
        var upload = Find(tenantId, uploadId);
        if (upload is null)
            return Result<FetchedMedia>.Failure(Gone, SocialFailureCodes.NotFound);
        if (upload.Rules != rules)
            return Result<FetchedMedia>.Failure(
                $"The file chosen is a {upload.Rules.What}, and this post needs a {rules.What}.", SocialFailureCodes.InvalidRequest);
        if (Volatile.Read(ref upload.Received) != upload.Length)
            return Result<FetchedMedia>.Failure(
                "The file has not finished arriving from your computer. Wait for it, or choose it again.", SocialFailureCodes.InvalidRequest);

        try
        {
            var file = new FileStream(upload.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Result<FetchedMedia>.Success(new FetchedMedia(file, upload.ContentType));
        }
        catch (FileNotFoundException)
        {
            return Result<FetchedMedia>.Failure(Gone, SocialFailureCodes.NotFound);
        }
        catch (IOException ex)
        {
            _log.LogError(ex, "Could not read upload {UploadId}.", uploadId);
            return Result<FetchedMedia>.Failure("GeekSocial could not read the file it was sent.", SocialFailureCodes.StoreUnavailable);
        }
    }

    /// <summary>How many files are held now, for every tenant. Tests read it.</summary>
    public int Count
    {
        get
        {
            lock (_lock)
                return _uploads.Count;
        }
    }

    public void Dispose()
    {
        List<Guid> ids;
        lock (_lock)
            ids = _uploads.Keys.ToList();
        foreach (var id in ids)
            Remove(id);
    }

    private static MediaRules? RulesFor(string? kind) =>
        kind == MediaRules.Picture.What ? MediaRules.Picture
        : kind == MediaRules.Video.What ? MediaRules.Video
        : null;

    private Upload? Find(Guid tenantId, Guid uploadId)
    {
        lock (_lock)
            return _uploads.TryGetValue(uploadId, out var upload) && upload.TenantId == tenantId ? upload : null;
    }

    private void Expire(Guid uploadId) => Remove(uploadId);

    /// <summary>Forgets the upload and deletes its file. A file another reader still has open is read to its end first.</summary>
    private void Remove(Guid uploadId)
    {
        Upload? upload;
        lock (_lock)
        {
            if (!_uploads.Remove(uploadId, out upload))
                return;
        }

        upload.Expiry?.Dispose();
        try
        {
            File.Delete(upload.Path);
        }
        catch (IOException ex)
        {
            _log.LogError(ex, "Could not delete the file of upload {UploadId}; it is still on GeekAPI's disk.", uploadId);
        }
    }

    /// <summary>Copies at most <paramref name="limit"/> bytes. Answers the count, or -1 when the source holds more.</summary>
    private static async Task<long> CopyAtMostAsync(Stream source, Stream target, long limit, CancellationToken ct)
    {
        var buffer = new byte[81920];
        long total = 0;
        while (true)
        {
            var read = await source.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0)
                return total;
            if (total + read > limit)
                return -1;
            await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            total += read;
        }
    }

    /// <summary>Whether the file's first bytes are those of its stated type: JPEG, PNG, GIF, or an MP4's <c>ftyp</c> box.</summary>
    private static async Task<bool> StartsAsStatedAsync(Upload upload, long written, CancellationToken ct)
    {
        var head = new byte[(int)Math.Min(12, written)];
        await using (var file = new FileStream(upload.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            var read = 0;
            while (read < head.Length)
            {
                var got = await file.ReadAsync(head.AsMemory(read), ct).ConfigureAwait(false);
                if (got == 0)
                    break;
                read += got;
            }

            if (read < head.Length)
                return false;
        }

        return upload.ContentType switch
        {
            "image/jpeg" => head.Length >= 3 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF,
            "image/png" => head.Length >= 8 && head.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }),
            "image/gif" => head.Length >= 6 && (head.AsSpan(0, 6).SequenceEqual("GIF87a"u8) || head.AsSpan(0, 6).SequenceEqual("GIF89a"u8)),
            "video/mp4" => head.Length >= 8 && head.AsSpan(4, 4).SequenceEqual("ftyp"u8),
            _ => false,
        };
    }

    private static string Types(MediaRules rules) => rules == MediaRules.Video ? "an MP4" : "a JPG, PNG or GIF";

    private static string Article(string contentType) => contentType switch
    {
        "image/jpeg" => "a JPG",
        "image/png" => "a PNG",
        "image/gif" => "a GIF",
        "video/mp4" => "an MP4",
        _ => contentType,
    };

    private static string Size(long bytes) => bytes switch
    {
        >= 1024 * 1024 => $"{(bytes / (1024d * 1024)).ToString("0.#", CultureInfo.InvariantCulture)} MB",
        >= 1024 => $"{(bytes / 1024d).ToString("0.#", CultureInfo.InvariantCulture)} KB",
        1 => "1 byte",
        _ => $"{bytes.ToString(CultureInfo.InvariantCulture)} bytes",
    };

    private sealed record ExpiryState(SocialUploads Owner, Guid Id);

    private sealed class Upload(Guid id, Guid tenantId, MediaRules rules, string contentType, long length, string path, DateTimeOffset expiresAt)
    {
        public Guid Id { get; } = id;
        public Guid TenantId { get; } = tenantId;
        public MediaRules Rules { get; } = rules;
        public string ContentType { get; } = contentType;
        public long Length { get; } = length;
        public string Path { get; } = path;
        public DateTimeOffset ExpiresAt { get; } = expiresAt;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public ITimer? Expiry { get; set; }

        /// <summary>Bytes written so far; written under <see cref="Gate"/>, read with Volatile.</summary>
        public long Received;
    }
}
