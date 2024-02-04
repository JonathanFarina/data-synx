using System;
using AppKit;
using CoreBluetooth;
using CoreGraphics;
using DataSynx.Models;
using DataSynx.Operations;
using Foundation;

namespace DataSynx
{
	[Register ("AppDelegate")]
	public class AppDelegate : NSApplicationDelegate
	{
		private NSStatusItem statusItem;
		private NSMenu menu;
		private MainWindow prefsWindow;
        private MainWindowController prefsWindowController;

        private UserConfig userConfig;
		private UserConfiguration userConfiguration;
        private SyncState _syncState = SyncState.Stopped;
        private FileOperations fileOps;

        public SyncState syncState
        {
            get
            {
                return _syncState;
            }
            set
            {
                _syncState = value;
                UpdateSync(value);
            }
        }

        public AppDelegate ()
		{
		}

		public override void DidFinishLaunching (NSNotification notification)
        {
            // Insert code here to initialize your application
            SetupFinderMenu();
                     
            userConfiguration = new UserConfiguration();
            prefsWindowController = new MainWindowController();
            fileOps = new FileOperations();

            //temp code
            //UserConfig uc = new UserConfig();
            //uc.id = new Guid().ToString();
            //uc.username = "jon@wckdrzr.com";
            //uc.password = "123456";
            //uc.syncLocation = "/Users/jonathanfarina/Development/git/data-synx/src/";
            //

            //userConfiguration.Config = uc;

            LoadConfig();

            prefsWindow = prefsWindowController.Window;

            if (prefsWindowController.ShowSignUp)
            {
                ShowPrefs();
            }
            else
            {
                StartSyncing();
            }
        }

        private void StartSyncing()
        {
            if (userConfig != null)
            {
                if (userConfig.syncLocation.Length > 0)
                {
                    if (fileOps.IsSyncing == false)
                    {
                        fileOps.StartSync(userConfig.syncLocation);
                        syncState = SyncState.Running;
                    }
                    else
                    {
                        fileOps.ToggleSync();
                    }
                }
            }
        }

        private void PauseSyncing()
        {
            fileOps.ToggleSync();
            syncState = SyncState.Paused;
        }

        private void SetupFinderMenu()
        {
            statusItem = NSStatusBar.SystemStatusBar.CreateStatusItem(NSStatusItemLength.Square);
            statusItem.Visible = true;
            statusItem.Menu = SetupMenu();
            NSImage icon = new NSImage("sync-small.png");
            statusItem.Button.Image = icon;
            icon.Size = new CoreGraphics.CGSize(20, 20);
        }

        private void LoadConfig()
        {
			userConfig = userConfiguration.ClientConfig;
            Account UserAccount = new Account();

            if (userConfig == null) //Login or sign up user
			{
                prefsWindowController.ShowSignUp = true;

                //temp code                
                UserAccount.Username = "jon@wckdrzr.com";
                UserAccount.Password = "12234345";
                UserAccount.Exists = true;
                UserAccount.LoggedIn = true;
                UserAccount.AccountTier = AccountTier.Lite;
                UserAccount.AccountType = AccountType.Personal;
                UserAccount.SpaceUsed = 23;
            }
			else
			{
                //authenticate user via remote and get extra account details
                //do auth here
                UserAccount.Username = userConfig.username;
                UserAccount.Password = userConfig.password;
                UserAccount.SyncLocation = userConfig.syncLocation;

                //replace this with the auth'd values from server
                UserAccount.Exists = true;
                UserAccount.LoggedIn = true;
                UserAccount.AccountTier = AccountTier.Lite;
                UserAccount.AccountType = AccountType.Personal;
                UserAccount.SpaceUsed = 23;

                prefsWindowController.UserAccount = UserAccount;
			}

            prefsWindowController.UserAccount.isDirty += (sender,e) => UserAccount_isDirty(prefsWindowController.UserAccount, e);
        }

        private void UserAccount_isDirty(Account sender, EventArgs e)
        {
            //The user has update the account info and we need to persist this back to disk and back to the server
            UserConfig updatedConfig = new UserConfig();
            updatedConfig.id = userConfig.id;
            updatedConfig.username = sender.Username;
            updatedConfig.password = sender.Password;
            updatedConfig.syncLocation = sender.SyncLocation;

            userConfiguration.ClientConfig = updatedConfig;

            //Update server with new user prefs
            ServerConfig updatedServerConfig = new ServerConfig();
            updatedServerConfig.id = userConfig.id; ;
            updatedServerConfig.username = updatedConfig.username;
            updatedServerConfig.password = updatedConfig.password;
            updatedServerConfig.AccountTier = sender.AccountTier;
            updatedServerConfig.AccountType = sender.AccountType;

            userConfiguration.ServerConfig = updatedServerConfig;
        }

        private NSMenu SetupMenu()
        {
			menu = new NSMenu();
            NSMenuItem item = new NSMenuItem("Data Synx is stopped");
            item.Enabled = false;
			item.Image = new NSImage("sync-small.png");

            NSMenuItem prefs = new NSMenuItem("Preferences");
            prefs.Activated += (sender, e) => { ShowPrefs(); };

            NSMenuItem pause_syncing = new NSMenuItem("Start Syncing");
            pause_syncing.Activated += (sender, e) => { PauseSyncing(); };

            pause_syncing.KeyEquivalent = "P";

            NSMenuItem quit = new NSMenuItem("Quit");
            quit.Activated += (sender, e) => { System.Diagnostics.Process.GetCurrentProcess().Kill(); };
			quit.KeyEquivalent = "q";
            menu.AddItem(item);
            menu.AddItem(NSMenuItem.SeparatorItem);
            menu.AddItem(prefs);
            menu.AddItem(NSMenuItem.SeparatorItem);
			menu.AddItem(pause_syncing);
            menu.AddItem(quit);

			return menu;
        }
        
        private void ShowPrefs()
        {
            NSApplication app = NSApplication.SharedApplication;
            app.ActivateIgnoringOtherApps(true);
            prefsWindow.MakeKeyAndOrderFront(this);
		}

        private void UpdateSync(SyncState syncState)
        {
            menu.Items[4].Activated -= null;

            switch (syncState)
            {
                case SyncState.Stopped:
                    {
                        menu.Items[0].Title = "Data Synx is Stopped";
                        menu.Items[4].Title = "Start Syncing";
                        menu.Items[4].Activated += (sender, e) => { StartSyncing(); };
                        break;
                    }
                case SyncState.Paused:
                    {
                        menu.Items[0].Title = "Data Synx is Paused";
                        menu.Items[4].Title = "Resume Syncing";
                        menu.Items[4].Activated += (sender, e) => { StartSyncing(); };
                        break;
                    }
                case SyncState.Running:
                    {
                        menu.Items[0].Title = "Data Synx is Running";
                        menu.Items[4].Title = "Pause Syncing";
                        menu.Items[4].Activated += (sender, e) => { PauseSyncing(); };
                        break;
                    }
                case SyncState.Error:
                    {
                        menu.Items[0].Title = "Data Synx is stopped";
                        menu.Items[4].Title = "Start Syncing";
                        menu.Items[4].Activated += (sender, e) => { StartSyncing(); };
                        break;
                    }
                default:
                    break;
            }
        }

        public override void WillTerminate (NSNotification notification)
		{
			// Insert code here to tear down your application
		}
	}
}

