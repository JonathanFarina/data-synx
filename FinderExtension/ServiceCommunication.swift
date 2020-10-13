//
//  ServiceCommunication.swift
//  Data Sync Finder Extention
//
//  Created by Jonathan Farina on 18/05/2020.
//  Copyright © 2020 Wckd Rzr. All rights reserved.
//

import Foundation

class ServiceCommunication  {
    
    var FinderRef:FinderSync?
    var localCache = [String:CacheEntry]()
    
    init(FinderReference: FinderSync) {
        FinderRef = FinderReference
        let center: DistributedNotificationCenter = DistributedNotificationCenter.default()
            center.addObserver(self, selector: #selector(recievedMessage), name: NSNotification.Name("DSF-SetSyncState"), object: nil)
            center.addObserver(self, selector: #selector(recievedMessage), name: NSNotification.Name("DSA-Ready"), object: nil)

    }
    
    func getSyncHash(filename: String) -> String{
           let str = filename.data(using: .utf8)?.sha1.hexString
           return (str)!
       }
    
    func isCached(_ fileHash: String) {
        
        /*
        let connection = NSXPCConnection(serviceName: "com.wckd-rzr.DataSynxAgent")
           connection.remoteObjectInterface = NSXPCInterface(with: DataSynxAgentProtocol.self)
           connection.resume()

        let DataSynxService = connection.remoteObjectProxyWithErrorHandler { error in
           print("Received error:", error)
         } as! DataSynxAgentProtocol
        
        DataSynxService.isCached(fileHash) { (answer) in
            print(answer)
        }
        */
    }
    
    func reconstructEntry(cacheEntry:String) -> CacheEntry
    {
        let _cacheEntry = cacheEntry.components(separatedBy: ":")
        let hash = _cacheEntry[0]
        let filename = _cacheEntry[1]
        let boolval:Bool! = Bool(_cacheEntry[2])
        let cacheStatusInt:Int! = Int(_cacheEntry[3])
        
        let entry = CacheEntry(filehash:hash, fileLocation: filename, isDirectory: boolval, status: CacheEntry.CacheStatus(rawValue: cacheStatusInt)!, isStale: false)
        
        return entry
    }
    
    func createMessageData(messsagePayload:CacheEntry) -> String {
        
        let encoder = JSONEncoder()
        let data = try! encoder.encode(messsagePayload)
        
        let messsagePayloadString = String(data: data, encoding: .utf8)!

        return String(messsagePayloadString)
    }
    
    @objc func recievedMessage(notification:NSNotification){
       
        NSLog ("Message Recieved from Data Sync Application \(notification.name)")
        
        if notification.name.rawValue == "DSF-SetSyncState" {
            
            NSLog ("Message Recieved from Data Sync Application to set the sync icon")
            
            let cEntry = reconstructEntry(messagePayload: notification.object as! String)
            let url = URL(fileURLWithPath: cEntry.fileLocation)
            
            FinderRef!.setBadge(for: url, syncStatus: cEntry.status.rawValue)
            removeFromLocalCache(entry: cEntry)
        }
        
        if notification.name.rawValue == "DSA-Ready" {
            //send cached entried for icon resolution
            //remove from local cache if we get a response
            NSLog("DSA Ready, Sending requests for cached entries")
            localCache.values.forEach { value in
                 sendMessage(name: "DSF-RequestSyncState",data: value )
            }
            
        }
    }
    
    func sendMessage(name: String, data:CacheEntry) {

        let message:String = createMessageData(messsagePayload: data)
        
        //cache the entry locally as the notification is async and we need to wait for the result to come back.
        //If DSA isn't running then we still need to be able to ask again later when it comes back online
        addToLocalCache(entry: data, isWaiting: true)
        
        let center: DistributedNotificationCenter = DistributedNotificationCenter.default()
        center.postNotificationName(NSNotification.Name(name), object: message, userInfo: nil, deliverImmediately: true)
    }
    
    func reconstructEntry(messagePayload:String) -> CacheEntry
    {
    
        let jsonData = messagePayload.data(using: .utf8)!
        let messsagePayloadCacheEntry = try! JSONDecoder().decode(CacheEntry.self, from: jsonData)
        
        return messsagePayloadCacheEntry

    }
    
    func addToLocalCache(entry:CacheEntry,isWaiting:Bool)
    {
        localCache[entry.fileLocation] = entry
    }
    
    func removeFromLocalCache(entry:CacheEntry)
    {
        localCache.removeValue(forKey: entry.fileLocation)
    }
    
}
