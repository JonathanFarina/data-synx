// Copyright Wckd Rzr 2020 - All Rights Reserved
// Unauthorized copying of this file, via any medium is strictly prohibited
// Proprietary and confidential
//
// Created by Jonathan Farina on 05/07/2020
//
// CloudObject.cs
//

using System;
using System.ComponentModel.DataAnnotations;

namespace DataSynx_Server.Models
{
    public class CloudObject
    {
        [Required]
        public string key { get; set; }

        [Required]
        public string filename { get; set; }

        [Required]
        public ulong? size { get; set; }

        [Required]
        public string type { get; set; }

        [Required]
        public string directory { get; set; }

        [Required]
        public DateTime? lastModified { get; set; }

        public string md5 { get; set; }
    }
}
