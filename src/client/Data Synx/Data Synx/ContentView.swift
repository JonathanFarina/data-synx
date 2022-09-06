//
//  ContentView.swift
//  Data Synx
//
//  Created by Jonathan Farina on 31/08/2022.
//

import SwiftUI

struct ContentView: View {
    let prefsController = PrefsController()
    var body: some View {

        VStack(alignment: .center){
            Spacer(minLength: 10)
            TabView
            {
                GeneralPref()
                    .tabItem {
                        Label("General", systemImage: "gearshape")
                    }
                AccountPref()
                    .tabItem {
                        Label("Account", systemImage: "person.crop.circle")
                    }
                Text("Sync")
                    .tabItem {
                        Label("Sync", systemImage: "arrow.triangle.2.circlepath")
                    }
            }

        }
//        .fixedSize(horizontal: true, vertical: false)
//        .frame(maxHeight: 900)
    }
    
}

struct ContentView_Previews: PreviewProvider {
    static var previews: some View {
        ContentView()
    }
}
