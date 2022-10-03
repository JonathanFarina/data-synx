using System;
namespace DataSynx_Client.Cache
{
    public struct CacheEntry
    {

        public enum CacheStatus 
        {
            Local, 
            Syncing,
            Complete,
            Unknown
        }

        public string filehash;
        public string fileLocation;
        public Boolean isDirectory;
        public CacheStatus status;
        public Boolean isStale;

    }
}


