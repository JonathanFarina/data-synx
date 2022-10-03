using System;
using System.Threading.Tasks;
using DataSynx.Communication;

using AppKit;
using Foundation;
using ObjCRuntime;

namespace DataSynx_Client
{
    public partial class ViewController : NSViewController
    {
		

		public ViewController(IntPtr handle) : base(handle)
		{
			ServiceCommunication sc = ServiceCommunication.Instance;
		}


		public override void ViewDidLoad()
		{
			base.ViewDidLoad();

			// Do any additional setup after loading the view.


		}

		public override NSObject RepresentedObject
        {
            get
            {
                return base.RepresentedObject;
            }
            set
            {
                base.RepresentedObject = value;
                // Update the view, if already loaded.
            }
        }


		public override void AwakeFromNib()
		{
			base.AwakeFromNib();

			// Create the Files Table Data Source and populate it
			var DataSource = new Delegates.DSX_TableViewDataSource();
			DataSource.Files.Add(new Delegates.DSX_Files("Files1", "Local"));
			DataSource.Files.Add(new Delegates.DSX_Files("Files2", "Remote"));
			DataSource.Files.Add(new Delegates.DSX_Files("Files3", "Local"));

			// Populate the Product Table
			FileTable.DataSource = DataSource;
			FileTable.Delegate = new Delegates.DSX_TableViewDelegate(DataSource);
		}

	}

}
