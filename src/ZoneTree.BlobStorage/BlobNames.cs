namespace ZoneTree.BlobStorage;

/// <summary>
/// The rules of the names of containers, blobs and metadata, and of content types. They are well-formed
/// text, since they are stored and sent as UTF-8. Container names also exclude control characters.
/// </summary>
internal static class BlobNames
{
  internal const int MaximumContainerLength = 256;
  internal const int MaximumBlobLength = 1024;
  internal const int MaximumMetadataLength = 8192;
  internal const int MaximumContentTypeLength = 8192;
  internal const int MaximumConditionLength = 1024;

  /// <exception cref="ArgumentException">The name is empty or blank, too long, has control characters, or is not well-formed text.</exception>
  internal static void ValidateContainer(string name)
  {
    if (string.IsNullOrWhiteSpace(name))
      throw new ArgumentException("A container needs a nonempty name.", nameof(name));
    if (name.Length > MaximumContainerLength)
      throw new ArgumentException($"A container name has at most {MaximumContainerLength} characters.", nameof(name));
    if (name.Any(char.IsControl) || !IsWellFormed(name))
      throw new ArgumentException("A container name must be well-formed text without control characters.", nameof(name));
  }

  /// <summary>Checks the options of a stage: those of an upload, without conditions, since a staged blob is always new.</summary>
  /// <exception cref="ArgumentException">The options have conditions, or their content type or metadata breaks the rules.</exception>
  internal static void ValidateStage(BlobUploadOptions options)
  {
    if (options?.Conditions != null)
      throw new ArgumentException("A stage takes no conditions: a staged blob is always new.", nameof(options));
    ValidateUpload(options);
  }

  /// <summary>Whether a name keeps the rules of container names.</summary>
  internal static bool IsContainer(string name)
      => !string.IsNullOrWhiteSpace(name) && name.Length <= MaximumContainerLength && !name.Any(char.IsControl) && IsWellFormed(name);

  /// <exception cref="ArgumentException">The name is empty, too long, or not well-formed text.</exception>
  internal static void ValidateBlob(string name) => Validate(name, "blob", MaximumBlobLength, nameof(name));

  /// <summary>Whether a name keeps the rules of blob names.</summary>
  internal static bool IsBlob(string name) => !string.IsNullOrEmpty(name) && name.Length <= MaximumBlobLength && IsWellFormed(name);

  /// <summary>
  /// Checks an upload's conditions, content type and metadata: well-formed text, with nonempty metadata names and at
  /// most <see cref="MaximumMetadataLength"/> characters in the metadata's names and values together.
  /// </summary>
  /// <exception cref="ArgumentException">A condition, content type, name or value breaks the rules, or the metadata is too long.</exception>
  internal static void ValidateUpload(BlobUploadOptions options)
  {
    if (options == null)
      return;
    ValidateConditions(options.Conditions, nameof(options));
    if (options.ContentType != null)
      Validate(options.ContentType, "content type", MaximumContentTypeLength, nameof(options));
    if (options.Metadata == null)
      return;
    var length = 0;
    foreach (var (key, value) in options.Metadata)
    {
      Validate(key, "metadata entry", MaximumMetadataLength, nameof(options));
      ArgumentNullException.ThrowIfNull(value, nameof(options));
      if (!IsWellFormed(value))
        throw new ArgumentException($"The value of metadata entry '{key}' must be well-formed text.", nameof(options));
      length += key.Length + value.Length;
    }
    if (length > MaximumMetadataLength)
      throw new ArgumentException($"A blob's metadata has at most {MaximumMetadataLength} characters.", nameof(options));
  }

  /// <exception cref="ArgumentException">A version tag of the conditions is too long, or is not well-formed text.</exception>
  internal static void ValidateConditions(BlobConditions conditions, string argument)
  {
    ValidateCondition(conditions?.IfMatch, argument);
    ValidateCondition(conditions?.IfNoneMatch, argument);
  }

  static void ValidateCondition(string versionTag, string argument)
  {
    if (versionTag?.Length > MaximumConditionLength)
      throw new ArgumentException($"The version tag of a condition has at most {MaximumConditionLength} characters.", argument);
    if (versionTag != null && !IsWellFormed(versionTag))
      throw new ArgumentException("The version tag of a condition must be well-formed text.", argument);
  }

  static void Validate(string name, string kind, int maximumLength, string argument)
  {
    if (string.IsNullOrEmpty(name))
      throw new ArgumentException($"A {kind} needs a nonempty name.", argument);
    if (name.Length > maximumLength)
      throw new ArgumentException($"A {kind} name has at most {maximumLength} characters.", argument);
    if (!IsWellFormed(name))
      throw new ArgumentException($"A {kind} name must be well-formed text.", argument);
  }

  /// <summary>Checks the prefix and the delimiter of a listing, which match names as text and must be well-formed.</summary>
  /// <exception cref="ArgumentException">The prefix or the delimiter is not well-formed text.</exception>
  internal static void ValidateListing(string prefix, string delimiter = null)
  {
    if (prefix != null && !IsWellFormed(prefix))
      throw new ArgumentException("A listing's prefix must be well-formed text.", nameof(prefix));
    if (delimiter != null && !IsWellFormed(delimiter))
      throw new ArgumentException("A listing's delimiter must be well-formed text.", nameof(delimiter));
  }

  /// <summary>Whether each surrogate of text is in a pair, so it turns into UTF-8 and back unchanged.</summary>
  static bool IsWellFormed(string text)
  {
    for (var index = 0; index < text.Length; ++index)
    {
      var character = text[index];
      if (char.IsHighSurrogate(character))
      {
        if (index + 1 == text.Length || !char.IsLowSurrogate(text[index + 1]))
          return false;
        ++index;
      }
      else if (char.IsLowSurrogate(character))
        return false;
    }
    return true;
  }
}
