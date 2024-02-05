FROM mcr.microsoft.com/dotnet/sdk:6.0 AS base
WORKDIR /app

COPY src/Wckdrzr.DataSynx.JournalServer/ src/Wckdrzr.DataSynx.JournalServer
COPY src/Wckdrzr.DataSynx.Common/ src/Wckdrzr.DataSynx.Common/
COPY src/Wckdrzr.DataSynx.Protocol.V1/ src/Wckdrzr.DataSynx.Protocol.V1/

FROM base as restore
RUN dotnet restore src/Wckdrzr.DataSynx.JournalServer/JournalServer/.

FROM restore as build
RUN dotnet publish --no-restore src/Wckdrzr.DataSynx.JournalServer/JournalServer/. -c Release -o out

FROM mcr.microsoft.com/dotnet/sdk:6.0 AS runtime
WORKDIR /app
COPY --from=build /app/out ./
EXPOSE 43210
ENTRYPOINT ["dotnet", "Wckdrzr.DataSynx.JournalServer.dll"]
