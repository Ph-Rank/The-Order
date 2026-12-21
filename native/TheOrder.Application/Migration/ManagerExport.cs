namespace TheOrder.Application.Migrations;

public sealed record ManagerExportNotice(string Field, string Message, int Count);

public sealed record ManagerExportPackage(string Manager, int Entries, ReadOnlyMemory<byte> Archive,
    ImmutableArray<ManagerExportNotice> Notices)
{
    public string Sha256 => ImportHash.Bytes(Archive.Span);
}
