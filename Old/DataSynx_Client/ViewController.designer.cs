// WARNING
//
// This file has been generated automatically by Visual Studio to store outlets and
// actions made in the UI designer. If it is removed, they will be lost.
// Manual changes to this file may not be handled correctly.
//
using Foundation;
using System.CodeDom.Compiler;

namespace DataSynx_Client
{
	[Register ("ViewController")]
	partial class ViewController
	{
		[Outlet]
		AppKit.NSTableColumn FileColumn { get; set; }

		[Outlet]
		AppKit.NSTableView FileTable { get; set; }

		[Outlet]
		AppKit.NSTableColumn SyncStatusColumn { get; set; }
		
		void ReleaseDesignerOutlets ()
		{
			if (FileTable != null) {
				FileTable.Dispose ();
				FileTable = null;
			}

			if (FileColumn != null) {
				FileColumn.Dispose ();
				FileColumn = null;
			}

			if (SyncStatusColumn != null) {
				SyncStatusColumn.Dispose ();
				SyncStatusColumn = null;
			}
		}
	}
}
