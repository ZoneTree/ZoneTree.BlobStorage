namespace ZoneTree.BlobStorage.Protocol;

/// <summary>The fields of a request or a reply: how one end writes them, and how the other end reads them.</summary>
internal sealed class WireFields<T>(Action<FormatWriter, T> write, FieldsReader<T> read)
{
  internal Action<FormatWriter, T> Write { get; } = write;

  internal FieldsReader<T> Read { get; } = read;
}

/// <summary>The fields many calls share.</summary>
internal static class Fields
{
  /// <summary>No fields, as of a request that names only its object, or a reply that a step is done.</summary>
  internal static readonly WireFields<ValueTuple> None = new(static (_, _) => { }, static (ref FormatReader _) => default);

  /// <summary>An id.</summary>
  internal static readonly WireFields<long> Id = new(static (writer, id) => writer.WriteLong(id), static (ref FormatReader reader) => reader.ReadLong());

  /// <summary>A flag.</summary>
  internal static readonly WireFields<bool> Flag = new(static (writer, flag) => writer.WriteBool(flag), static (ref FormatReader reader) => reader.ReadBool());

  /// <summary>A byte.</summary>
  internal static readonly WireFields<byte> Byte = new(static (writer, value) => writer.WriteByte(value), static (ref FormatReader reader) => reader.ReadByte());

  /// <summary>A name.</summary>
  internal static readonly WireFields<string> Name = new(static (writer, name) => writer.WriteString(name), static (ref FormatReader reader) => reader.ReadString());

  /// <summary>Two names.</summary>
  internal static readonly WireFields<(string, string)> Names = new(static (writer, names) =>
  {
    writer.WriteString(names.Item1);
    writer.WriteString(names.Item2);
  }, static (ref FormatReader reader) => (reader.ReadString(), reader.ReadString()));

  /// <summary>A list of names.</summary>
  internal static readonly WireFields<string[]> NameList = new(static (writer, names) => writer.WriteStrings(names), static (ref FormatReader reader) => reader.ReadStrings());

  /// <summary>A guid.</summary>
  internal static readonly WireFields<Guid> Guid = new(static (writer, id) => writer.WriteGuid(id), static (ref FormatReader reader) => reader.ReadGuid());

  /// <summary>Bytes, with their length.</summary>
  internal static readonly WireFields<ReadOnlyMemory<byte>> Bytes = new(static (writer, bytes) => writer.WriteBytes(bytes.Span),
      static (ref FormatReader reader) => reader.ReadBytes());

  /// <summary>A message whose own reader reads it whole.</summary>
  internal static WireFields<T> Message<T>(Func<ReadOnlyMemory<byte>, T> read) where T : IWireMessage
      => new(static (writer, message) => message.Write(writer), (ref FormatReader reader) => read(reader.ReadRest()));

  /// <summary>A message whose own reader reads it in place.</summary>
  internal static WireFields<T> InPlace<T>(FieldsReader<T> read) where T : IWireMessage
      => new(static (writer, message) => message.Write(writer), read);

  /// <summary>The fields of a protocol of their own, which the end that reads them reads as bytes.</summary>
  internal static readonly WireFields<RawFields> Raw = new(static (writer, fields) => fields.Write(writer),
      static (ref FormatReader reader) => new RawFields(reader.ReadRest()));
}

/// <summary>Fields of a protocol of their own: a message one end writes, which the other end reads as bytes.</summary>
internal readonly struct RawFields
{
  readonly IWireMessage message;

  internal RawFields(IWireMessage message) => this.message = message;

  internal RawFields(ReadOnlyMemory<byte> bytes) => Bytes = bytes;

  /// <summary>The bytes, at the end that read them.</summary>
  internal ReadOnlyMemory<byte> Bytes { get; }

  internal void Write(FormatWriter writer)
  {
    if (message != null)
      message.Write(writer);
    else
      writer.WriteRaw(Bytes.Span);
  }
}

/// <summary>
/// A call of a service, declared once for both its ends: the service and name it goes by, and the fields of its
/// request and of its reply. A request for an object by what names it, its target, carries the target before its
/// fields, as the object's kind writes it.
/// </summary>
/// <param name="service">Wire service identifier.</param>
/// <param name="name">Operation name.</param>
/// <param name="request">Request codec.</param>
/// <param name="reply">Reply codec.</param>
/// <param name="isLong">Whether every request of the call waits as long as its work takes with its data.</param>
/// <param name="longFor">Which requests of the call wait as long as their work takes, for a call whose fields decide it, as an action does.</param>
/// <param name="content">The payload eligible for streaming.</param>
/// <param name="withContent">Replaces just the payload, leaving the other request fields intact.</param>
internal sealed class WireCall<TRequest, TReply>(string service, string name, WireFields<TRequest> request, WireFields<TReply> reply,
    bool isLong = false, Func<TRequest, bool> longFor = null,
    Func<TRequest, ReadOnlyMemory<byte>> content = null, Func<TRequest, ReadOnlyMemory<byte>, TRequest> withContent = null)
{
  internal Func<TRequest, ReadOnlyMemory<byte>> Content { get; } = content;
  internal Func<TRequest, ReadOnlyMemory<byte>, TRequest> WithContent { get; } = withContent;

  internal string Service { get; } = service;

  internal string Name { get; } = name;

  internal WireFields<TRequest> Request { get; } = request;

  internal WireFields<TReply> Reply { get; } = reply;

  /// <summary>Whether its sender waits as long as its work takes with its data, rather than a request's time, for every request of it.</summary>
  internal bool IsLong { get; } = isLong;

  /// <summary>Whether a request of the call waits as long as its work takes with its data, rather than a request's time.</summary>
  internal bool IsLongFor(TRequest fields) => IsLong || (longFor != null && longFor(fields));

  /// <summary>The request as it goes on the wire, its target written first.</summary>
  internal WireMessage<(TTarget Target, TRequest Fields, WireCall<TRequest, TReply> Call)> Message<TTarget>(TTarget target, TRequest fields)
      where TTarget : IWireMessage
      => new((target, fields, this), static (writer, request) =>
      {
        request.Target.Write(writer);
        request.Call.Request.Write(writer, request.Fields);
      });

  /// <summary>Reads the reply of the call.</summary>
  /// <exception cref="InvalidDataException">The reply is malformed. The server did what the call asks for.</exception>
  internal TReply ReadReply(ReadOnlyMemory<byte> reply)
  {
    var reader = new FormatReader(reply);
    TReply value;
    try
    {
      value = Reply.Read(ref reader);
    }
    catch (ArgumentException error)
    {
      // As for a time out of range, which is no fault of the call's arguments.
      throw new InvalidDataException("A reply holds a value out of range.", error);
    }
    reader.EnsureEnd();
    return value;
  }
}

/// <summary>
/// The targets of calls, which a request writes before its fields: what the call acts on, as the object's kind names it.
/// A target is a value with a static writer, so naming one allocates nothing.
/// </summary>
internal static class WireTarget
{
  internal static NoWireTarget None => default;

  /// <summary>An object by its id.</summary>
  internal static WireMessage<long> Id(long id) => new(id, static (writer, id) => writer.WriteLong(id));

  /// <summary>An object by its name.</summary>
  internal static WireMessage<string> Named(string name) => new(name, static (writer, name) => writer.WriteString(name));
}

/// <summary>The target of a call that names nothing, which writes nothing.</summary>
internal readonly struct NoWireTarget : IWireMessage
{
  public void Write(FormatWriter writer)
  {
  }
}
