using PureGate.Socket.Protocol;

namespace ZoneTree.BlobStorage.Protocol;

internal static class WireErrors
{
  /// <summary>
  /// Whether an error refuses a write: one its own request, the blob's state or the quota causes, found before
  /// anything is stored. After any other error the write may have been stored.
  /// </summary>
  internal static bool IsRefusal(Exception error)
      => error is ArgumentException or BlobConditionFailedException or BlobQuotaExceededException or BlobCorruptionException;

  /// <summary>The error a batch's reply has for one of its writes, which refuses that write alone.</summary>
  /// <remarks>Throws an error that refuses nothing, after which the write may have been stored.</remarks>
  internal static Exception ReadRefusal(string code, string message)
  {
    var error = From(code, message);
    return IsRefusal(error) ? error : throw error;
  }

  internal static string CodeOf(Exception error) => error switch
  {
    BlobContainerNotFoundException => "container_missing",
    BlobContainerAlreadyExistsException => "container_exists",
    BlobNotFoundException => "blob_missing",
    BlobUploadNotFoundException => "upload_missing",
    BlobConditionFailedException => "condition",
    BlobCorruptionException => "corrupt",
    BlobQuotaExceededException => "quota",
    UnauthorizedAccessException => SocketProtocolError.Unauthorized,
    OperationCanceledException => SocketProtocolError.Cancelled,
    ArgumentOutOfRangeException => "range",
    ArgumentNullException => "null",
    ArgumentException => "argument",
    InvalidDataException => SocketProtocolError.ProtocolError,
    InvalidOperationException => "invalid",
    _ => SocketProtocolError.HandlerFailed
  };

  internal static Exception From(string code, string message) => code switch
  {
    "container_missing" => new BlobContainerNotFoundException(message),
    "container_exists" => new BlobContainerAlreadyExistsException(message),
    "blob_missing" => new BlobNotFoundException(message),
    "upload_missing" => new BlobUploadNotFoundException(message),
    "condition" => new BlobConditionFailedException(message),
    "corrupt" => new BlobCorruptionException(message),
    "quota" => new BlobQuotaExceededException(message),
    SocketProtocolError.Unauthorized => new UnauthorizedAccessException(message),
    SocketProtocolError.Cancelled => new OperationCanceledException(message),
    "range" => new ArgumentOutOfRangeException(null, message),
    "null" => new ArgumentNullException(null, message),
    "argument" => new ArgumentException(message),
    "invalid" => new InvalidOperationException(message),
    SocketProtocolError.ProtocolError => new InvalidDataException(message),
    _ => new IOException(message)
  };
}
