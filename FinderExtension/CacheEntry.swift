//
//  CacheEntry.swift
//  Data Sync
//
//  Created by Jonathan Farina on 15/05/2020.
//  Copyright © 2020 Wckd Rzr. All rights reserved.
//

import Foundation

 struct CacheEntry: Codable
{
    enum CacheStatus: Int,Codable
    {
         case Local = 0
         case Syncing = 1
         case Complete = 2
         case Unknown = 3
    }
    var filehash:String
    var fileLocation:String
    var isDirectory:Bool
    var status:CacheStatus
    var isStale:Bool

}
