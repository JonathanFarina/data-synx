//
//  AccountPref.swift
//  Data Synx
//
//  Created by Jonathan Farina on 31/08/2022.
//

import SwiftUI

struct AccountPref: View {
    @State private var showGreeting = true
    var body: some View {
        VStack(alignment: .leading, spacing: 20.0){
            Toggle("Start Data Synx at system startup", isOn: $showGreeting)
            Toggle("Hide Dock Icon", isOn: $showGreeting)
            Toggle("Start Data Synx at system startup", isOn: $showGreeting)
            Toggle("Hide Dock Icon", isOn: $showGreeting)
            Toggle("Start Data Synx at system startup", isOn: $showGreeting)
            Toggle("Hide Dock Icon", isOn: $showGreeting)
            Toggle("Start Data Synx at system startup", isOn: $showGreeting)
            Toggle("Hide Dock Icon", isOn: $showGreeting)
            Divider()
            Text("About Datasynx: v1.0.0")
        }
        .padding(20)
        .frame(width: 500, height: 450)
    }
}

struct AccountPref_Previews: PreviewProvider {
    static var previews: some View {
        AccountPref()
    }
}
