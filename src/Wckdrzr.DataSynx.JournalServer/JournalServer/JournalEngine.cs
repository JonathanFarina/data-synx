using System;
using System.Collections.Specialized;
using System.Text.Json;
using System.Threading.Tasks.Dataflow;
using Wckdrzr.DataSynx.Common.Collections;
using Wckdrzr.DataSynx.Common.Models.Journal;
using Wckdrzr.DataSynx.JournalServer.InboundConnection;
using Wckdrzr.DataSynx.JournalServer.Persistance;
using Wckdrzr.DataSynx.JournalServer.Persistance.Mongo;
using Wckdrzr.DataSynx.Protocol.V1;

namespace Wckdrzr.DataSynx.JournalServer
{
	public class JournalEngine
	{
		public const double SERVER_VERSION = 1.0;

		private IStorage database;

        public JournalEngine()
		{
            database = new MongoStorage();
        }

		public void Start()
		{
            
        }

		public void Stop()
		{
            

        }

		private JournalEntry GetJournal(string guid, string FullyQulifiedFileName)
		{
			//get journals for the given filename
			//return Jounral record
			return database.GetJournalEntry(guid,FullyQulifiedFileName);
        }

		public JournalEntry CommitJournal(JournalEntry clientView)
		{
            //get what blocks we have
            JournalEntry serverView = GetJournal(clientView.UserGUID,clientView.FullyQualifiedFilename);
			JournalEntry needRecords = new JournalEntry();
			OrderedDictionary<long, HashRecord> needBlockList = new OrderedDictionary<long, HashRecord>();

            //if we don't have this file tell the client to write the blocks to the DBS,
            //we do this by sending an empty block list and setting the state flag to 'NeedBlocks'
            if (serverView.BlockList.Count == 0)
			{
				clientView.State = JournalState.NeedBlocks;
				return clientView;
			}

			//if the block count is the same on both records we need to check if any blocks have changed
			//eg: This would be an update. So we check the hashs
			if (serverView.BlockList.Count == clientView.BlockList.Count)
			{
				foreach (KeyValuePair<long, HashRecord> checkBlockEntry in clientView.BlockList)
				{
					if (serverView.BlockList.ContainsKey(checkBlockEntry.Key))
					{
                        //block position is the same but hashes differ so we do one lask check
                        //before we accept the client
                        if (serverView.BlockList[checkBlockEntry.Key].Hash!=checkBlockEntry.Value.Hash)
						{
							//check the clients block has a newer timestamp and if so accept it
							if (serverView.BlockList[checkBlockEntry.Key].Timestamp<= checkBlockEntry.Value.Timestamp)
							{
                                needBlockList.Add(checkBlockEntry.Key, checkBlockEntry.Value);
                            }
						}
                    }
					else
					{
                        //the incoming journal block hasnt been seen before so lets add it
                        needBlockList.Add(checkBlockEntry.Key, checkBlockEntry.Value);
                    }
				}
				if (needBlockList.Count>0)
				{
                    clientView.BlockList = needBlockList;
                    clientView.State = JournalState.NeedBlocks;
                    return clientView;
                }
				else
				{
					clientView.State = JournalState.Ok;
					return clientView;
                }
			}

            //if the block counts are different then the file has changed so we need to update
            if (serverView.BlockList.Count != clientView.BlockList.Count)
            {
				//our version of the record is older than the clients
				if (serverView.LastUpdated < clientView.LastUpdated)
				{
					foreach (KeyValuePair<long, HashRecord> checkBlockEntry in clientView.BlockList)
					{
						if (serverView.BlockList.ContainsKey(checkBlockEntry.Key))
						{
							//block position is the same but hashes differ so we do one lask check
							//before we accept the client
							if (serverView.BlockList[checkBlockEntry.Key].Hash != checkBlockEntry.Value.Hash)
							{
                                //check the clients block has a newer timestamp and if so accept it
                                if (serverView.BlockList[checkBlockEntry.Key].Timestamp <= checkBlockEntry.Value.Timestamp)
                                {
                                    needBlockList.Add(checkBlockEntry.Key, checkBlockEntry.Value);
                                }
                            }
						}
						else //we don't have the block so request it
						{
                            needBlockList.Add(checkBlockEntry.Key, checkBlockEntry.Value);
                        }
                    }
				}
				else //our version is newer than the client
				{
					//the client has sent us a file that is timestamped older than our file
					//so for now we assume our file is "better" until this becomes a bug!
				}

                if (needBlockList.Count > 0)
                {
                    clientView.BlockList = needBlockList;
                    clientView.State = JournalState.NeedBlocks;
                    return clientView;
                }
                else
                {
                    clientView.State = JournalState.Ok;
                    return clientView;
                }
            }

			//we should never get here!
			return clientView;
        }

		public Journal List(string guid, long LastUpdated)
		{
			return database.List(guid,LastUpdated);
		}

		public bool Authorise(string username, string password)
		{
			
			return true;
		}
	}
}

