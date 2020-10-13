using System;
using System.Threading.Tasks;
using AppKit;
using Foundation;
using ObjCRuntime;

namespace DataSynx

{
    public partial class ViewController : NSViewController
	{
		public static string notificationName = "sweetspot.fetch.event";
		private static NSString NSNotificationName = new NSString(notificationName);
		private static string handleNotificationName = "Jon:";
		private static Selector handleNotificationSelector = new Selector(handleNotificationName);

		public ViewController(IntPtr handle) : base(handle)
        {
        }

        public override void ViewDidLoad()
        {
            base.ViewDidLoad();

			// Do any additional setup after loading the view.

			Console.WriteLine("Listening for Local Notifications");
			StartListeningForLocalNotifications();

			Console.WriteLine("Listening for Distributed Notifications");
			StartListeningForDistributedNotifications();


			Task.Run(() => {
				while (true)
				{
					//System.Threading.Thread.Sleep(2000);
					//var distMsg = "Local Notification: " + Guid.NewGuid().ToString();
					//Console.WriteLine("Sending: " + distMsg);
					//SendLocalNotification(distMsg);

					System.Threading.Thread.Sleep(4000);
					var localMsg = "Distributed Notification: " + Guid.NewGuid().ToString();
					Console.WriteLine("Sending: " + localMsg);
					SendDistributedNotification(localMsg);
				}
			});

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
			FilesTable.DataSource = DataSource;
			FilesTable.Delegate = new Delegates.DSX_TableViewDelegate(DataSource);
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

		public void StartListeningForDistributedNotifications()
		{
			var center = getDistributedNotificationCenter();
			var subscriber = new Subscriber();

			// listen using DeliveryImmediately behavior
			center.AddObserver(this, handleNotificationSelector, notificationName, null, NSNotificationSuspensionBehavior.DeliverImmediately);


			// listen with null anObject
			//			center.AddObserver(subscriber, handleNotificationSelector, notificationName, null);
			//
			//			// listen with NSString, and empty NSString fromObject
			//			center.AddObserver(subscriber, handleNotificationSelector, notificationName, new NSString());
			//
			//			// listen with NSString, delegate and null fromObject
			//			center.AddObserver (NSNotificationName, subscriber.HandleNotification, null);
			//
			//			// listen with NSString, delegate and empty NSString fromObject
			//			center.AddObserver (NSNotificationName, subscriber.HandleNotification, new NSString());
		}


		public static void StartListeningForLocalNotifications()
		{
			var center = getLocalNotificationCenter();
			var subscriber = new Subscriber();
			center.AddObserver(subscriber, handleNotificationSelector, (NSString)notificationName, null);
		}

		public static void SendDistributedNotification(string payload)
		{
			var center = getDistributedNotificationCenter();
			center.PostNotificationName(notificationName, new NSString(payload));
		}

		public static void SendLocalNotification(string payload)
		{
			var center = getLocalNotificationCenter();
			center.PostNotificationName(notificationName, new NSString(payload));
		}

		private static NSDistributedNotificationCenter getDistributedNotificationCenter()
		{
			return (NSDistributedNotificationCenter)NSDistributedNotificationCenter.DefaultCenter;
		}

		private static NSNotificationCenter getLocalNotificationCenter()
		{
			return NSNotificationCenter.DefaultCenter as NSNotificationCenter;
		}

		[Export("Jon:")]
		public void HandleNotification(NSNotification notification)
		{
			var notificationString = notification.Object as NSString;
			Console.WriteLine("Boo!: " + notificationString);
		}

	}
}
