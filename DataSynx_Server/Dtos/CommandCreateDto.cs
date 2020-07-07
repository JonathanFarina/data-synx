using System;
using System.ComponentModel.DataAnnotations;

namespace DataSynx_Server.Dtos
{
    public class CommandCreateDto
    {

        //public int Id { get; set; }
        [Required]
        [MaxLength(250)]
        public string Howto { get; set; }

        [Required]
        public string Line { get; set; }

        [Required]
        public string Platform { get; set; }

    }
}
