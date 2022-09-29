using System;
using Foundation;
using AppKit;
using CoreGraphics;
using System.Drawing;

namespace DataSynx
{
	public partial class MainWindowController : NSWindowController
	{
		public Account UserAccount { get; set; }
        public bool UserAccountDirty { get; set; } = false;
        public bool ShowSignUp { get; set; }
        
        public new MainWindow Window
        {
            get { return (MainWindow)base.Window; }
        }

        public MainWindowController(IntPtr handle) : base(handle)
		{	
		}

		[Export("initWithCoder:")]
		public MainWindowController(NSCoder coder) : base(coder)
		{
		}

		public MainWindowController() : base("MainWindow")
		{
		}

		public override void AwakeFromNib()
		{
			base.AwakeFromNib();

			base.Window.WillClose += (sender, e) => { CloseWindowClicked(Window); };

            //Enable toolbar items
            GeneralSettings.Enabled = true;
			AccountSettings.Enabled = true;
			SyncSettings.Enabled = true;

			if (ShowSignUp)
			{
                NavBar.SelectedItemIdentifier = AccountSettingsView.Identifier;
                this.Window.SetContentSize(SignupView.Frame.Size);
                this.Window.ContentView = SignupView;
            }
			else
			{
				//set first item ans swtich view
				NavBar.SelectedItemIdentifier = GeneralSettings.Identifier;
                this.Window.SetContentSize(GeneralSettingsView.Frame.Size);
                this.Window.ContentView = GeneralSettingsView;
			}
        }

        //Toolbar Actions
        #region Toolbar Actions
        partial void AccountClicked(NSObject sender)
        {
			//setup the view
			AccountUsername.StringValue = UserAccount.Username;
			AccountPassword.StringValue = UserAccount.Password;
			AccountTypeLabel.StringValue = UserAccount.AccountType.ToString();
			AccountTierLabel.StringValue = UserAccount.AccountTier.ToString();
            AccountSizeLabel.StringValue = UserAccount.SpaceUsed.ToString() + "MB";

			if (UserAccount.LoggedIn)
				AccountSettingsActionButtonObject.Title = "Sign Out";

            this.Window.SetContentSize(AccountSettingsView.Frame.Size);
            this.Window.ContentView = AccountSettingsView;

        }

        partial void GeneralClicked(NSObject sender)
		{
            this.Window.SetContentSize(GeneralSettingsView.Frame.Size);
            this.Window.ContentView = GeneralSettingsView;

        }

        partial void SyncClicked(NSObject sender)
        {
			DataSynxFileLocation.StringValue = UserAccount.SyncLocation;
            this.Window.SetContentSize(SyncSettingsView.Frame.Size);
            this.Window.ContentView = SyncSettingsView;
        }
        #endregion

        #region AccountSettings

        partial void AccountSettingsActionButton(NSObject sender)
        {

            if (UserAccount.LoggedIn)
			{
				UserAccount.LoggedIn = false;
                AccountSettingsActionButtonObject.Title = "Sign In";
            }
			else
			{
                UserAccount.LoggedIn = true;
                AccountSettingsActionButtonObject.Title = "Sign Out";
            }
        }

        #endregion

        partial void DatasynxFileLocationButton(NSObject sender)
        {
            NSOpenPanel dialog = new NSOpenPanel();
			dialog.Title = "Choose a location to syncronise";
			dialog.ShowsResizeIndicator = true;
			dialog.ShowsHiddenFiles = false;
            dialog.AllowsMultipleSelection = false;
            dialog.CanChooseFiles = false;
			dialog.CanChooseDirectories = true;
            dialog.CanCreateDirectories = true;

			var dialogResult = dialog.RunModal();

            if (dialogResult != 0)
			{
                UserAccount.SyncLocation = dialog.Url.ToString();
                DataSynxFileLocation.StringValue = dialog.Url.ToString();
			}
			else
			{
				return;
			}

        }

		void CloseWindowClicked (NSWindow sender)
		{
            UserAccount.IsDirty();
		}
    }
}
