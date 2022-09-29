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
	[Register ("MainWindowController")]
	partial class MainWindowController
	{
		[Outlet]
		AppKit.NSSecureTextField AccountPassword { get; set; }

		[Outlet]
		AppKit.NSToolbarItem AccountSettings { get; set; }

		[Outlet]
		AppKit.NSButton AccountSettingsActionButtonObject { get; set; }

		[Outlet]
		AppKit.NSView AccountSettingsView { get; set; }

		[Outlet]
		AppKit.NSTextField AccountSizeLabel { get; set; }

		[Outlet]
		AppKit.NSTextField AccountTierLabel { get; set; }

		[Outlet]
		AppKit.NSTextField AccountTypeLabel { get; set; }

		[Outlet]
		AppKit.NSTextField AccountUsername { get; set; }

		[Outlet]
		AppKit.NSTextField DataSynxFileLocation { get; set; }

		[Outlet]
		AppKit.NSToolbarItem GeneralSettings { get; set; }

		[Outlet]
		AppKit.NSView GeneralSettingsView { get; set; }

		[Outlet]
		AppKit.NSToolbar NavBar { get; set; }

		[Outlet]
		AppKit.NSView SignupView { get; set; }

		[Outlet]
		AppKit.NSToolbarItem SyncSettings { get; set; }

		[Outlet]
		AppKit.NSView SyncSettingsView { get; set; }

		[Action ("AccountClicked:")]
		partial void AccountClicked (Foundation.NSObject sender);

		[Action ("AccountSettingsActionButton:")]
		partial void AccountSettingsActionButton (Foundation.NSObject sender);

		[Action ("DatasynxFileLocationButton:")]
		partial void DatasynxFileLocationButton (Foundation.NSObject sender);

		[Action ("GeneralClicked:")]
		partial void GeneralClicked (Foundation.NSObject sender);

		[Action ("ShowDataSynxBadge:")]
		partial void ShowDataSynxBadge (Foundation.NSObject sender);

		[Action ("StartOnSystemStartup:")]
		partial void StartOnSystemStartup (Foundation.NSObject sender);

		[Action ("SyncClicked:")]
		partial void SyncClicked (Foundation.NSObject sender);
		
		void ReleaseDesignerOutlets ()
		{
			if (AccountPassword != null) {
				AccountPassword.Dispose ();
				AccountPassword = null;
			}

			if (AccountSettings != null) {
				AccountSettings.Dispose ();
				AccountSettings = null;
			}

			if (AccountSettingsActionButtonObject != null) {
				AccountSettingsActionButtonObject.Dispose ();
				AccountSettingsActionButtonObject = null;
			}

			if (AccountSettingsView != null) {
				AccountSettingsView.Dispose ();
				AccountSettingsView = null;
			}

			if (SignupView != null) {
				SignupView.Dispose ();
				SignupView = null;
			}

			if (AccountSizeLabel != null) {
				AccountSizeLabel.Dispose ();
				AccountSizeLabel = null;
			}

			if (AccountTierLabel != null) {
				AccountTierLabel.Dispose ();
				AccountTierLabel = null;
			}

			if (AccountTypeLabel != null) {
				AccountTypeLabel.Dispose ();
				AccountTypeLabel = null;
			}

			if (AccountUsername != null) {
				AccountUsername.Dispose ();
				AccountUsername = null;
			}

			if (DataSynxFileLocation != null) {
				DataSynxFileLocation.Dispose ();
				DataSynxFileLocation = null;
			}

			if (GeneralSettings != null) {
				GeneralSettings.Dispose ();
				GeneralSettings = null;
			}

			if (GeneralSettingsView != null) {
				GeneralSettingsView.Dispose ();
				GeneralSettingsView = null;
			}

			if (NavBar != null) {
				NavBar.Dispose ();
				NavBar = null;
			}

			if (SyncSettings != null) {
				SyncSettings.Dispose ();
				SyncSettings = null;
			}

			if (SyncSettingsView != null) {
				SyncSettingsView.Dispose ();
				SyncSettingsView = null;
			}
		}
	}
}
