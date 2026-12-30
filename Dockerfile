FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /repo
COPY global.json Directory.Build.props ./
COPY src/StockReservation/StockReservation.csproj src/StockReservation/
RUN dotnet restore src/StockReservation
COPY src/ src/
RUN dotnet publish src/StockReservation -c Release --no-restore -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "StockReservation.dll"]
