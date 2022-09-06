//
//  MainPref.swift
//  Data Synx
//
//  Created by Jonathan Farina on 31/08/2022.
//

import SwiftUI

struct GeneralPref: View {
    @State private var showGreeting = true
    var body: some View {
        VStack(alignment: .leading, spacing: 20.0){
            Toggle("Start Data Synx at system startup", isOn: $showGreeting)
            Toggle("Hide Dock Icon", isOn: $showGreeting)
            Divider()
            Text("About Datasynx: v1.0.0")
        }
        .padding(20)
        .frame(width: 400.0, height: 150.0)
    }
}

struct GeneralPref_Previews: PreviewProvider {
    static var previews: some View {
        GeneralPref()
    }
}
