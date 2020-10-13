using System;
using Foundation;
using ObjCRuntime;

namespace DataSynx.Communication
{
    public sealed class ServiceCommunication:NSObject
    {
        private static readonly ServiceCommunication instance = new ServiceCommunication();
		private static string handleNotificationName = "recievedMessage:";
		private static Selector handleNotificationSelector = new Selector(handleNotificationName);

		// Explicit static constructor to tell C# compiler
		// not to mark type as beforefieldinit
		static ServiceCommunication()
        {
        }

        private ServiceCommunication()
        {
			StartListeningForDistributedNotifications("DSF - RequestSyncState");
			StartListeningForLocalNotifications("Local - CacheDataUpdated");

			Console.WriteLine("Posting a 'DataSynx Ready to recieve' message");
			SendMessage(Scope.Remote, "DSA-Ready", null);

        }

        public static ServiceCommunication Instance
        {
            get
            {
                return instance;
            }
        }

		public void StartListeningForDistributedNotifications(string topic)
		{
			var center = getDistributedNotificationCenter();

			center.AddObserver(this, handleNotificationSelector, topic, null, NSNotificationSuspensionBehavior.DeliverImmediately);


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


        public void StartListeningForLocalNotifications(string topic)
        {
            var center = getLocalNotificationCenter();

            center.AddObserver(this, handleNotificationSelector, (NSString)topic, null);
        }


        private static NSDistributedNotificationCenter getDistributedNotificationCenter()
		{
			return (NSDistributedNotificationCenter)NSDistributedNotificationCenter.DefaultCenter;
		}

		private static NSNotificationCenter getLocalNotificationCenter()
		{
			return NSNotificationCenter.DefaultCenter as NSNotificationCenter;
		}


        public enum Scope
        {
			Local,
			Remote
        }

		public void SendMessage(Scope scope, string topic, string payload)
		{
			NSNotificationCenter center;

			if (scope == Scope.Remote)
			{
				 center = getDistributedNotificationCenter();
			}
			else
            {
				 center = getLocalNotificationCenter();
            }

			center.PostNotificationName(topic, new NSString(payload));
		}


		[Export("recievedMessage:")]
		public void RecievedMessage(NSNotification notification)
		{
			if (notification.Name == "DSF-RequestSyncState")
            {
					
            }

			var notificationString = notification.Object as NSString;
			Console.WriteLine("Boo!: " + notificationString);
		}
	}
}
