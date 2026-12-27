namespace ZoneTree.BlobStorage.Server.Daemon;

/// <summary>A blob or a folder as a command names it: <c>container/name</c>, or <c>container/folder/</c> with a slash at the end.</summary>
internal readonly record struct BlobPath(string Container, string Name)
{
  /// <summary>Whether it names a folder, or the whole container.</summary>
  internal bool IsFolder => Name.Length == 0 || Name.EndsWith('/');

  /// <summary>The folder with this name, which is the container itself for no name.</summary>
  internal string Folder => IsFolder ? Name : Name + "/";

  internal static BlobPath Parse(string text)
  {
    var slash = text.IndexOf('/');
    var path = slash < 0 ? new BlobPath(text, "") : new BlobPath(text[..slash], text[(slash + 1)..]);
    return path.Container.Length != 0 ? path : throw new ArgumentException($"'{text}' has no container. Name a blob as container/name.");
  }

  /// <summary>Reads a path that has to name one blob.</summary>
  internal static BlobPath ParseBlob(string text)
      => Parse(text) is { IsFolder: false } path ? path : throw new ArgumentException($"'{text}' is a folder. Name one blob as container/name.");

  /// <summary>The path of a blob with a file name, if this is a folder to put it in.</summary>
  internal BlobPath For(string name) => IsFolder ? this with { Name = Name + name[(name.LastIndexOf('/') + 1)..] } : this;

  public override string ToString() => $"{Container}/{Name}";
}
