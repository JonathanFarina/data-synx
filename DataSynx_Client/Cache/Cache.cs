using System;
using System.Collections.Generic;
using Foundation;
using DataSynx.Communication;
using System.Linq;

namespace DataSynx_Client.Cache
{
    public sealed class Cache
    {
        private static Cache instance = null;
        private static readonly object padlock = new object();

        Dictionary<String, CacheEntry> fileCache = new Dictionary<string, CacheEntry>();
        static string cacheFilename;
        Boolean cacheInitialised = false;

        //"cacheDataUpdated"

        public int CacheSize
        {
            get
            {
                return fileCache.Count;
            }
        }

        public Dictionary<String, CacheEntry> CacheData
        {
            get
            {
                return fileCache;
            }
        }

        Cache()
        {
            cacheFilename = "/Users/jonathanfarina/Wckd Rzr Documents/cache.json";
            InitialiseCache(cacheFilename);

        }

        public static Cache Instance
        {
            get
            {
                lock (padlock)
                {
                    if (instance ==null)
                    {
                        instance = new Cache();
                    }
                    return instance;
                }
            }
        }

        private void InitialiseCache(string filename)
        {
            if (!cacheInitialised)
            {
                LoadCache();

                cacheInitialised = true;
            }
        }

        private void LoadCache()
        {
            fileCache.Clear();

            //load json into fileCache
        }

        public void AddEntry(CacheEntry entry)
        {
            var hash = Cryptography.Instance.GetStringHash(entry.fileLocation,Cryptography.HashMethod.MD5, Cryptography.EncodingType.Base64);
            entry.filehash = Cryptography.Instance.GetFileHash(entry.fileLocation, Cryptography.HashMethod.MD5, Cryptography.EncodingType.Base64);

            Console.WriteLine("Adding Cache Entry - " + entry.fileLocation);
            fileCache.Add(hash, entry);

            Console.WriteLine("Sending Cache Updated Message");
            ServiceCommunication.Instance.SendMessage(ServiceCommunication.Scope.Local, "Local - CacheDataUpdated", null);
        }

        

        public CacheEntry GetCachedEntry(CacheEntry entry)
        {
            var hash = Cryptography.Instance.GetStringHash(entry.fileLocation, Cryptography.HashMethod.MD5, Cryptography.EncodingType.Base64);

            if (fileCache.ContainsKey(hash))
            {
                CacheEntry found = fileCache[hash];
                found.isStale = false;
                return found;
            }
            else
            {

                //add to cache and return
                AddEntry(entry);

                //this is a local file (the finder just told us its found it) so lets set its Sync status to local
                entry.status = CacheEntry.CacheStatus.Local;

                //notifiy observers the cache has been refreshed
                //sendCacheUpdateMessage();
                return entry;
                   
            }
        }

        /// <summary>
        /// Interogate the Cache by integer. Used for iterating round the cache rather than seeking a key.
        /// </summary>
        /// <param name="key"></param>
        /// <returns>CacheEntry</returns>
        public CacheEntry GetCachedEntry(int key)
        {
            try
            {
                return fileCache.ElementAt(key).Value;
            }
            catch (Exception)
            {
                return new CacheEntry();
            }    
        }


        public void FlushCache()
        {

            //serialise the cache to disk

        }
    }
}
