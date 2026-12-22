FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json ./
COPY src/SeatReservation.Api/SeatReservation.Api.csproj src/SeatReservation.Api/
RUN dotnet restore src/SeatReservation.Api/SeatReservation.Api.csproj
COPY src/SeatReservation.Api/ src/SeatReservation.Api/
RUN dotnet publish src/SeatReservation.Api/SeatReservation.Api.csproj --configuration Release \
    --no-restore --output /app/publish -p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app/publish ./
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "SeatReservation.Api.dll"]
