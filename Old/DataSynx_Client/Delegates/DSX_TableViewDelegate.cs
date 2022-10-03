using System;
using AppKit;

namespace DataSynx_Client.Delegates
{
    public class DSX_TableViewDelegate : NSTableViewDelegate
    {
        DataSynx_Client.Cache.Cache dsc = Cache.Cache.Instance;
        private const string CellIdentifier = "ProdCell";
        private DSX_TableViewDataSource DataSource;

        public DSX_TableViewDelegate(DSX_TableViewDataSource dataSource)
        {
            this.DataSource = dataSource;
        }

        public override NSView GetViewForItem(NSTableView tableView, NSTableColumn tableColumn, nint row)
        {
            int IndexRow = Convert.ToInt16(row);

            Cache.CacheEntry cacheEntry = dsc.GetCachedEntry(IndexRow);


            NSTextField view = (NSTextField)tableView.MakeView(CellIdentifier, this);
            if (view == null)
            {
                view = new NSTextField();
                view.Identifier = CellIdentifier;
                view.BackgroundColor = NSColor.Clear;
                view.Bordered = false;
                view.Selectable = false;
                view.Editable = false;      
            }

            // Setup view based on the column selected
            switch (tableColumn.Title)
            {
                case "File":
                    view.StringValue = DataSource.Files[(int)row].File;
                    break;
                case "Sync Status":
                    view.StringValue = DataSource.Files[(int)row].SyncStatus;
                    break;
            }

            return view;
        }
    }
}
