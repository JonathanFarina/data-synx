using System;
using System.Collections.Generic;
using DataSynx_Server.Models;

namespace DataSynx_Server.Data
{
    public class MockCommanderRepo : ICommanderRepo
    {
        public MockCommanderRepo()
        {
        }

        public void CreateCommand(Command cmd)
        {
            throw new NotImplementedException();
        }

        public void DeleteCommand(Command cmd)
        {
            throw new NotImplementedException();
        }

        public IEnumerable<Command> GetAllCommands()
        {
            var commands = new List<Command>
            {
                 new Command { Id = 0, Howto = "Cut Bread", Line = "Get Knife", Platform = "Chopping Board" },
                 new Command { Id = 1, Howto = "Make Tea", Line = "Boil and Dunk", Platform = "Kettle and Cup" },
                 new Command { Id = 2, Howto = "Boil Egg", Line = "Boil Water", Platform = "Kettle" }
            };

            return commands;
        }

        public Command GetCommandById(int id)
        {
            return new Command { Id = 0, Howto = "Boil Egg", Line = "Boil Water", Platform = "Kettle" };
        }

        public bool SaveChanges()
        {
            throw new NotImplementedException();
        }

        public void UpdateCommand(Command cmd)
        {
            throw new NotImplementedException();
        }
    }
}
