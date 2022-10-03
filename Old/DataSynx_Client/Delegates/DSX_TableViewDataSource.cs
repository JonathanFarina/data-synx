using System;
using System.Collections.Generic;
using AppKit;

namespace DataSynx_Client.Delegates
{
    public class DSX_TableViewDataSource: NSTableViewDataSource
    {
        DataSynx_Client.Cache.Cache dsc = Cache.Cache.Instance;
        public List<DSX_Files> Files = new List<DSX_Files>();

        public DSX_TableViewDataSource()
        {
          foreach (Cache.CacheEntry entry in dsc.CacheData.Values)
          {
                Files.Add(new DSX_Files(entry.fileLocation, entry.status.ToString()));
          }
        }

        public override nint GetRowCount(NSTableView tableView)
        {
            return Files.Count;
        }
    }
}
