using AppKit;
using FinderSync;
using Foundation;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using DataSynx.Communication;
using DataSynx_Logging;

namespace DataSynx_FinderExtension
{
    [Register("FinderSync")]
    public partial class FinderSync : FIFinderSync
    {
        public override void BeginRequestWithExtensionContext(NSExtensionContext context)
        {
        }

        ServiceCommunication comms = ServiceCommunication.Instance;
        
        public FinderSync():base()
        {
        
            var rootMonitoring = "/Users/jonathanfarina/WckdRzrDocuments";

            NSLogger.NSLog("Setting the directory to listen to changes");

            var rootMonitoringUrl = new NSUrl(rootMonitoring, true);
            FIFinderSyncController.DefaultController.DirectoryUrls = new NSSet(rootMonitoringUrl);
        
            NSLogger.NSLog("Setting the finder badges 1.3");

            FIFinderSyncController.DefaultController.SetBadgeImage(new NSImage("local.png"), "Local File", "local");
            FIFinderSyncController.DefaultController.SetBadgeImage(new NSImage("sync.png"), "Syncing", "sync");
            FIFinderSyncController.DefaultController.SetBadgeImage(new NSImage("complete.png"), "Complete", "complete");
            FIFinderSyncController.DefaultController.SetBadgeImage(new NSImage("unknown.png"), "Unknown", "unknown");

            NSLogger.NSLog("All finder badges set");
        }

        public override void BeginObservingDirectory(NSUrl url)
        {
            NSLogger.NSLog("Finder has started Observing the files");
            //base.BeginObservingDirectory(url);
        }

        public override void EndObservingDirectory(NSUrl url)
        {
            //base.EndObservingDirectory(url);
            NSLogger.NSLog("Finder has stopped Observing the files");
        }

        public override void RequestBadgeIdentifier(NSUrl url)
        {
            //base.RequestBadgeIdentifier(url);
            NSLogger.NSLog($"Requesting a new badge identifier for {url.Path}");
        
            FIFinderSyncController.DefaultController.SetBadgeIdentifier("unknown", url);

            comms.SendMessage(ServiceCommunication.Scope.Remote, "DSF-RequestSyncState", url.Path);
        }


        public override NSMenu GetMenu(FIMenuKind menuKind)
        {
            NSMenu menu = new NSMenu("");
            menu.AddItem("Menu Item from C#", new ObjCRuntime.Selector("sampleAction:"), "");
            return menu;
        }


        public override string ToolbarItemName
        {
            get
            {
                return "FinderExtension";
            }
        }

        public override string ToolbarItemToolTip
        {
            get
            {
                return "FinderExtension: Click the toolbar item for a menu.";
            }
        }

        public override NSImage ToolbarItemImage
        {
            get
            {
                return NSImage.ImageNamed(NSImageName.MobileMe);
            }
        }

        [Export("sampleAction:")]
        public void Action(NSObject sender)
        {
            NSLogger.NSLog("CLICK from the Extension");
        }
    }
}
