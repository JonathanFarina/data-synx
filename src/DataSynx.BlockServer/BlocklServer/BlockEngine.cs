using DataSynx.Common.Collections;
using DataSynx.Common.Models.Block;
using DataSynx.BlockServer.Persistance;
using DataSynx.BlockServer.Persistance.Mongo;

namespace DataSynx.BlockServer
{
    public class BlockEngine
	{
		public const double SERVER_VERSION = 1.0;

		private IStorage database;

        public BlockEngine()
		{
            database = new MongoStorage();
        }

		public void Start()
		{
            
        }

		public void Stop()
		{
            

        }

		private Block GetBlock(string guid, string FullyQulifiedFileName)
		{
			//get journals for the given filename
			//return Jounral record
			return database.GetBlock(guid,FullyQulifiedFileName);
        }

		public Block CommitBlock(Block clientView)
		{
			throw new NotImplementedException();
        }

		public bool Authorise(string username, string password)
		{
			return true;
		}
	}
}

