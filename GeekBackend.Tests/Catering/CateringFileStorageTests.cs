using GeekAPI.Services.Catering;
using GeekApplication.Storage;

namespace GeekBackend.Tests.Catering;

/// <summary>P1.5: signed links per business, never across businesses; and presigning that matches AWS's own published example.</summary>
public class CateringFileStorageTests
{
    private static readonly CateringStorageSettings Bucket = new("geek-cater-files", "us-east-1", "AKIDEXAMPLE", "secret", null);
    private static CateringFileStorage Storage() => new(Bucket, TimeProvider.System);

    [Fact]
    public void Presigning_matches_the_aws_documented_example()
    {
        // docs.aws.amazon.com/AmazonS3/latest/API/sigv4-query-string-auth.html: GET examplebucket/test.txt, 2013-05-24, 86400 s.
        var url = AwsSignatureV4.PresignedUrl(
            "GET", "AKIAIOSFODNN7EXAMPLE", "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY", "us-east-1", "s3",
            "examplebucket.s3.amazonaws.com", "/test.txt", new DateTimeOffset(2013, 5, 24, 0, 0, 0, TimeSpan.Zero), TimeSpan.FromSeconds(86400));
        Assert.EndsWith("&X-Amz-Signature=aeeed9bbccd4d02ee5c0109b86d86835f995330da4c265957d157751f604d404", url, StringComparison.Ordinal);
        Assert.StartsWith("https://examplebucket.s3.amazonaws.com/test.txt?X-Amz-Algorithm=AWS4-HMAC-SHA256", url, StringComparison.Ordinal);
    }

    [Fact]
    public void An_upload_lands_under_its_businesss_prefix_and_purpose()
    {
        var business = Guid.NewGuid();
        var upload = Storage().StartUpload(business, CateringFileStorage.Purposes["proof"], "image/jpeg")!;
        Assert.StartsWith($"{business:N}/proof/", upload.Key, StringComparison.Ordinal);
        Assert.EndsWith(".jpg", upload.Key, StringComparison.Ordinal);
        Assert.Contains($"/{upload.Key}?", upload.UploadUrl, StringComparison.Ordinal);
        Assert.True(CateringFileStorage.Owns(business, upload.Key, out _));
    }

    [Fact]
    public void A_file_uploaded_by_one_business_cannot_be_read_with_a_link_signed_for_another()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var photo = Storage().StartUpload(a, CateringFileStorage.Purposes["proof"], "image/png")!;

        Assert.NotNull(Storage().View(a, photo.Key));
        Assert.Null(Storage().View(b, photo.Key));
        Assert.Null(Storage().View(b, $"{b:N}/../{a:N}/proof/x.png"));
        Assert.Null(Storage().View(b, $"/{a:N}/proof/x.png"));
        Assert.Null(Storage().View(b, $"{b:N}/secrets/x.png"));
        Assert.Null(Storage().View(b, $"{b:N}/proof/"));
    }

    [Fact]
    public void Guest_visible_files_get_longer_view_links_than_private_ones()
    {
        var business = Guid.NewGuid();
        var storage = Storage();
        var logo = storage.StartUpload(business, CateringFileStorage.Purposes["logo"], "image/png")!;
        var proof = storage.StartUpload(business, CateringFileStorage.Purposes["proof"], "image/png")!;
        Assert.Contains("X-Amz-Expires=86400", storage.View(business, logo.Key)!.Value.Url, StringComparison.Ordinal);
        Assert.Contains("X-Amz-Expires=300", storage.View(business, proof.Key)!.Value.Url, StringComparison.Ordinal);
    }

    [Fact]
    public void An_s3_compatible_host_is_addressed_path_style_and_unset_storage_signs_nothing()
    {
        var r2 = new CateringFileStorage(Bucket with { Host = "account.r2.cloudflarestorage.com", Region = "auto" }, TimeProvider.System);
        var upload = r2.StartUpload(Guid.NewGuid(), CateringFileStorage.Purposes["menu"], "image/webp")!;
        Assert.StartsWith("https://account.r2.cloudflarestorage.com/geek-cater-files/", upload.UploadUrl, StringComparison.Ordinal);

        var none = new CateringFileStorage(null, TimeProvider.System);
        Assert.False(none.IsConfigured);
        Assert.Null(none.StartUpload(Guid.NewGuid(), CateringFileStorage.Purposes["proof"], "image/png"));
    }
}
