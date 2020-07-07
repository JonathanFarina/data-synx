using System;
using System.Collections.Generic;
using DataSynx_Server.Models;

namespace DataSynx_Server.Data
{
    public interface ICommanderRepo
    {
        IEnumerable<Command> GetAllCommands();
        Command GetCommandById(int id);
        void CreateCommand(Command cmd);
        void UpdateCommand(Command cmd);
        void DeleteCommand(Command cmd);

        bool SaveChanges();
    }
}
