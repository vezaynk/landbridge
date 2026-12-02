FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props ./
COPY src/ src/
RUN dotnet publish src/Landbridge.Preview/Landbridge.Preview.csproj -c Release -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://+:8082
ENV Preview__ListenPort=8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "Landbridge.Preview.dll"]
