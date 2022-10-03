// WARNING
//
// This file has been generated automatically by Visual Studio to store outlets and
// actions made in the UI designer. If it is removed, they will be lost.
// Manual changes to this file may not be handled correctly.
//
using Foundation;
using System.CodeDom.Compiler;

namespace DataSynx
{
	[Register ("ViewController")]
	partial class ViewController
	{
		[Outlet]
		AppKit.NSTableColumn FileColumn { get; set; }

		[Outlet]
		AppKit.NSTableView FilesTable { get; set; }

		[Outlet]
		AppKit.NSTableColumn SyncColumn { get; set; }
		
		void ReleaseDesignerOutlets ()
		{
			if (FileColumn != null) {
				FileColumn.Dispose ();
				FileColumn = null;
			}

			if (FilesTable != null) {
				FilesTable.Dispose ();
				FilesTable = null;
			}

			if (SyncColumn != null) {
				SyncColumn.Dispose ();
				SyncColumn = null;
			}
		}
	}
}
