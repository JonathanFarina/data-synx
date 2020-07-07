using System;
using AutoMapper;
using DataSynx_Server.Dtos;
using DataSynx_Server.Models;

namespace DataSynx_Server.Profiles

{
    public class CommandsProfle : Profile
    {
        public CommandsProfle()
        {
            CreateMap<Command, CommandReadDto>();
            CreateMap<CommandCreateDto, Command>();
            CreateMap<CommandUpdateDto, Command>();
            CreateMap<Command, CommandUpdateDto>();
        }
    }
}
