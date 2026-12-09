// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS;

/// <summary>
/// The element names, limits and defaults of the GridFS specification.
/// </summary>
internal static class GridFSWireFormat
{
    public const String ChunkDataElement = "data";
    public const String ChunkFilesIdElement = "files_id";
    public const String ChunkNumberElement = "n";
    public const String ChunksCollectionSuffix = ".chunks";
    public const String ChunksIndexName = "files_id_1_n_1";

    /// <summary>
    /// The chunk size of the GridFS specification, 255 KiB.
    /// </summary>
    public const Int32 DefaultChunkSizeBytes = 255 * 1024;

    public const String FileChunkSizeElement = "chunkSize";
    public const String FileFilenameElement = "filename";
    public const String FileLengthElement = "length";
    public const String FileMd5Element = "md5";
    public const String FileMetadataElement = "metadata";
    public const String FileUploadDateElement = "uploadDate";
    public const String FilesCollectionSuffix = ".files";
    public const String FilesIndexName = "filename_1_uploadDate_1";
    public const String IdElement = "_id";

    /// <summary>
    /// The largest chunk size, 15 MiB, which keeps a chunk document well below the 16 MiB BSON limit.
    /// </summary>
    public const Int32 MaximumChunkSizeBytes = 15 * 1024 * 1024;

    /// <summary>
    /// Throws when <paramref name="bucketName"/> cannot name a GridFS bucket. Other namespace errors are left to the
    /// server.
    /// </summary>
    /// <exception cref="ArgumentException">The name is empty, contains <c>$</c> or <c>\0</c>, is <c>system</c> or starts with <c>system.</c>.</exception>
    public static void ValidateBucketName(String bucketName, String parameterName)
    {
        ArgumentNullException.ThrowIfNull(bucketName, parameterName);
        if (bucketName.Length == 0)
            throw new ArgumentException("The GridFS bucket name must not be empty.", parameterName);

        if (bucketName.Contains('$') || bucketName.Contains('\0'))
            throw new ArgumentException($"The GridFS bucket name '{bucketName}' must not contain '$' or '\\0'.", parameterName);

        if (String.Equals(bucketName, "system", StringComparison.Ordinal) || bucketName.StartsWith("system.", StringComparison.Ordinal))
            throw new ArgumentException($"The GridFS bucket name '{bucketName}' must not be 'system' or start with 'system.'.", parameterName);
    }

    /// <summary>
    /// Throws when <paramref name="chunkSizeBytes"/> is outside 1 byte to 15 MiB.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The chunk size is out of range.</exception>
    public static void ValidateChunkSize(Int32 chunkSizeBytes, String parameterName)
    {
        if (chunkSizeBytes is < 1 or > MaximumChunkSizeBytes)
        {
            throw new ArgumentOutOfRangeException(parameterName, chunkSizeBytes,
                                                  $"The GridFS chunk size must be between 1 and {MaximumChunkSizeBytes} bytes.");
        }
    }
}
