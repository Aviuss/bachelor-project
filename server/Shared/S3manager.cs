using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Transfer;

namespace Shared;

public class S3manager
{
    private readonly string bucket;
    private readonly TransferUtility transfer;

    public IAmazonS3 Client { get; }

    public S3manager(string endpoint, string region, string accessKey, string secretKey, string bucket)
    {
        var credentials = new BasicAWSCredentials(accessKey, secretKey);
        var config = new AmazonS3Config
        {
            ServiceURL = endpoint,
            AuthenticationRegion = region,
            ForcePathStyle = true,
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
        };
        Client = new AmazonS3Client(credentials, config);
        transfer = new TransferUtility(Client);
        this.bucket = bucket;
    }

    public Task DownloadResource(string key, string locationTo, string name, CancellationToken cancellationToken = default) =>
        transfer.DownloadAsync(new TransferUtilityDownloadRequest
        {
            BucketName = bucket,
            Key = key,
            FilePath = Path.Combine(locationTo, name),
        }, cancellationToken);

    public Task WriteResource(string key, string locationFrom, string name, CancellationToken cancellationToken = default) =>
        transfer.UploadAsync(Path.Combine(locationFrom, name), bucket, key, cancellationToken);

    public async Task DeleteResource(string key)
    {
        try
        {
            await Client.DeleteObjectAsync(bucket, key);
        }
        catch (AmazonS3Exception e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
        }
    }

    public async Task<long?> ResourceSize(string key)
    {
        try
        {
            var metadata = await Client.GetObjectMetadataAsync(bucket, key);
            return metadata.ContentLength;
        }
        catch (AmazonS3Exception e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }
}
