// Copyright Wckd Rzr 2020 - All Rights Reserved
// Unauthorized copying of this file, via any medium is strictly prohibited
// Proprietary and confidential
//
// Created by Jonathan Farina on 07/07/2020
//
// Notification.cs
//
using System;
namespace DataSynx_Server.Models
{
    public class Notification
    {
        public string Message { get; set; }
        public string clientId { get; set; }
        public DateTime messageTime { get; set; }
    }
}
