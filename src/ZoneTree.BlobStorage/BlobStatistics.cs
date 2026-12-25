namespace ZoneTree.BlobStorage;

/// <summary>The storage of a container.</summary>
/// <param name="Container">The container's name.</param>
/// <param name="Blobs">Its blobs, staged ones among them, without their earlier versions.</param>
/// <param name="Bytes">The bytes of its blobs.</param>
/// <param name="StoredBytes">
/// Bytes occupied by sealed volumes and the part of each open volume its blobs reach.
/// </param>
/// <param name="BytesWritten">The bytes uploaded to it since the server started.</param>
/// <param name="BytesRead">The bytes downloads read from it since the server started.</param>
/// <param name="Uploads">The uploads to it since the server started.</param>
/// <param name="Downloads">The downloads from it since the server started.</param>
/// <param name="Deletes">The blobs deleted from it since the server started.</param>
/// <param name="Versions">The earlier versions it keeps, delete markers among them.</param>
/// <param name="VersionBytes">The bytes of the earlier versions it keeps.</param>
/// <param name="UploadBytes">The bytes of the parts of its uploads that have not completed or been aborted.</param>
/// <remarks>A container's quota bounds <see cref="Blobs"/>, and the sum of <see cref="Bytes"/>, <see cref="VersionBytes"/> and <see cref="UploadBytes"/>.</remarks>
public sealed record BlobContainerStatistics(
    string Container, long Blobs, long Bytes, long StoredBytes,
    long BytesWritten, long BytesRead, long Uploads, long Downloads, long Deletes, long Versions, long VersionBytes, long UploadBytes);

/// <summary>The blob storage of the server.</summary>
/// <param name="Containers">The containers whose records it holds.</param>
/// <param name="Blobs">Their blobs.</param>
/// <param name="Bytes">The bytes of their blobs.</param>
/// <param name="StoredBytes">Total volume file size on disk.</param>
/// <param name="BytesWritten">The bytes written to volumes since it started.</param>
/// <param name="BytesRead">The bytes read from volumes since it started.</param>
public sealed record BlobServerStatistics(
    int Containers, long Blobs, long Bytes, long StoredBytes, long BytesWritten, long BytesRead);
