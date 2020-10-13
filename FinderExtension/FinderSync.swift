//
//  FinderSync.swift
//  DataSynxFinderExtension
//
//  Created by Jonathan Farina on 18/05/2020.
//  Copyright © 2020 Wckd Rzr. All rights reserved.
//

import Cocoa
import FinderSync

class FinderSync: FIFinderSync {

    var myFolderURL = URL(fileURLWithPath: "/Users/jonathanfarina/Wckd Rzr Documents")
    var sc:ServiceCommunication?
    
    override init() {
        super.init()
        
        NSLog("Data Sync Finder Extension launched from %@", Bundle.main.bundlePath as NSString)
        
        sc = ServiceCommunication(FinderReference: self)

        // Set up the directory we are syncing.
        
        FIFinderSyncController.default().directoryURLs = [self.myFolderURL]
        // Set up images for our badge identifiers. For demonstration purposes, this uses off-the-shelf images.
            FIFinderSyncController.default().setBadgeImage(NSImage(named: "local")!, label: "Local File", forBadgeIdentifier: "local")
            FIFinderSyncController.default().setBadgeImage(NSImage(named: "sync")!, label: "Syncing", forBadgeIdentifier: "sync")
            FIFinderSyncController.default().setBadgeImage(NSImage(named: "complete")!, label: "Complete", forBadgeIdentifier: "complete")
            FIFinderSyncController.default().setBadgeImage(NSImage(named: "unknown")!, label: "Unknown", forBadgeIdentifier: "unknown")
    }
    
    // MARK: - Primary Finder Sync protocol methods
    
    override func beginObservingDirectory(at url: URL) {
        // The user is now seeing the container's contents.
        // If they see it in more than one view at a time, we're only told once.
        NSLog("beginObservingDirectoryAtURL: %@", url.path as NSString)
    }
    
    
    override func endObservingDirectory(at url: URL) {
        // The user is no longer seeing the container's contents.
        NSLog("endObservingDirectoryAtURL: %@", url.path as NSString)
    }
    
    override func requestBadgeIdentifier(for url: URL) {
        NSLog("requestBadgeIdentifierForURL: %@", url.path as NSString)
        
        let hash = (sc?.getSyncHash(filename: url.absoluteString))!
        let normalizedPath = url.path.decomposedStringWithCanonicalMapping
        
        let entry = CacheEntry(filehash: hash, fileLocation: normalizedPath, isDirectory:  url.hasDirectoryPath, status: .Unknown, isStale: false)
        sc!.sendMessage(name: "DSF-RequestSyncState",data: entry)
        
        NSLog("The value for the file is: \(normalizedPath)")
        
        setBadge(for: url, syncStatus: 3)
    }
    
     func setBadge(for url: URL, syncStatus: Int){
        
        var badgeIdentifier = "local"
        //let whichBadge = syncStatus
        
        switch syncStatus {
        case 0:
            badgeIdentifier = "local"
        case 1:
            badgeIdentifier = "sync"
        case 2:
            badgeIdentifier = "complete"
        default:
            badgeIdentifier = "unknown"
        }
        
        let normalizedPath = url.path.decomposedStringWithCanonicalMapping
        NSLog("Setting Badge: \(normalizedPath) and Sync State \(syncStatus) and badge \(badgeIdentifier)")
        FIFinderSyncController.default().setBadgeIdentifier(badgeIdentifier, for: URL(fileURLWithPath: normalizedPath) )
    }
    
    // MARK: - Menu and toolbar item support
    
    override var toolbarItemName: String {
        return "FinderSy"
    }
    
    override var toolbarItemToolTip: String {
        return "FinderSy: Click the toolbar item for a menu."
    }
    
    override var toolbarItemImage: NSImage {
        return NSImage(named: NSImage.cautionName)!
    }
    
    override func menu(for menuKind: FIMenuKind) -> NSMenu {
        // Produce a menu for the extension.
        let menu = NSMenu(title: "")
        menu.addItem(withTitle: "Example Menu Item", action: #selector(sampleAction(_:)), keyEquivalent: "")
        return menu
    }
    
    @IBAction func sampleAction(_ sender: AnyObject?) {
        let target = FIFinderSyncController.default().targetedURL()
        let items = FIFinderSyncController.default().selectedItemURLs()
        
        let item = sender as! NSMenuItem
        NSLog("sampleAction: menu item: %@, target = %@, items = ", item.title as NSString, target!.path as NSString)
        for obj in items! {
            NSLog("    %@", obj.path as NSString)
        }
    }

}

