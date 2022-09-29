using System;
using JournalServer.Persistance;
using JournalServer.Persistance.Mongo;

namespace JournalServer
{
	public class JournalEngine
	{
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

		private JournalRecord GetJournal(string FullyQulifiedFileName)
		{
			//get journals for the given filename
			//return Jounral record
			return database.GetJournalEntry(FullyQulifiedFileName);
        }

		private JournalRecord CommitJournal(JournalRecord incomingJournal)
		{
			JournalRecord knownJournal = GetJournal(incomingJournal.FullyQualifiedFilename);
			JournalRecord needRecords = new JournalRecord();

			//we don't have this file so tell the client to write the blocks to the DBS,
			//we do this by sending an empty block list and setting the state flag to 'NeedBlocks'
			if (knownJournal.BlockList.Count == 0)
			{
				needRecords.UserGUID = incomingJournal.UserGUID;
				needRecords.FullyQualifiedFilename = incomingJournal.FullyQualifiedFilename;
				needRecords.BlockList = incomingJournal.BlockList;
				needRecords.State = JournalState.NeedBlocks;
				return needRecords;
			}

			//if the block count is the same on both records we need to check if any blocks have changed
			//eg: This would be an update. So we check the hashs
			if (knownJournal.BlockList.Count == incomingJournal.BlockList.Count)
			{
				//the incoming record has a newer timestamp and therefore contains new or updated blocks
				if (incomingJournal.LastUpdated > knownJournal.LastUpdated)
				{
					foreach (KeyValuePair<string, HashRecord> blockentry in knownJournal.BlockList)
					{
						if (!incomingJournal.BlockList.ContainsKey(blockentry.Key))
						{
							//the incoming request has newer blocks so we accept it
							if (incomingJournal.LastUpdated > knownJournal.LastUpdated)
							{
								//Update the DJS but we need to tell the client to update the DBS
								database.CommitJournalEntry(incomingJournal);
                            }
						}
					}
                    incomingJournal.State = JournalState.NeedBlocks;
					return incomingJournal;
				}
			}

            //if we don't have all the blocks then we need to ask for the missing blocks
            if (knownJournal.BlockList.Count < incomingJournal.BlockList.Count)
            {
                foreach (KeyValuePair<string, HashRecord> blockentry in incomingJournal.BlockList)
                {
                    if (!knownJournal.BlockList.ContainsKey(blockentry.Key))
                    {
                        //we don't have this key so add it to our "Need Blocks list"
                        needRecords.BlockList.Add(blockentry.Key, blockentry.Value);
                    }
                }
                needRecords.State = (needRecords.BlockList.Count > 0) ? JournalState.NeedBlocks : JournalState.Ok;
                return needRecords;
            }
        }

		private List<JournalRecord> List(long LastUpdated)
		{
			return database.List(LastUpdated);
		}
	}
}

