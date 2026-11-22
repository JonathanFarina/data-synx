using System.Globalization;
using DataSynx.Sync.CrashHelper;
using DataSynx.Sync.State;

// Writes transactions to a sync state database as fast as it can, printing each one's number once it's committed,
// until it's killed. Usage: DataSynx.Sync.CrashHelper <database path> <account id>
using var db = SyncStateDb.Open(args[0], Guid.Parse(args[1]));
var next = db.Cursor is { } cursor ? long.Parse(cursor, CultureInfo.InvariantCulture) + 1 : 1;
for (var i = next; ; i++)
{
    using (var tx = db.Begin())
    {
        CrashModel.Apply(tx, i);
        tx.SetCursor(i.ToString(CultureInfo.InvariantCulture));
        tx.Commit();
    }

    Console.Out.WriteLine(i);
    Console.Out.Flush();
}
