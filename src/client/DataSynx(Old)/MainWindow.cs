using System;

using Foundation;
using AppKit;

namespace DataSynx
{
	public partial class MainWindow : NSWindow
	{
		public bool ShowSignUp { get; set; }

		public MainWindow (IntPtr handle) : base (handle)
		{
		}

		[Export ("initWithCoder:")]
		public MainWindow (NSCoder coder) : base (coder)
		{
		}

		public override void AwakeFromNib ()
		{
			base.AwakeFromNib ();
			
        }
    }
}
