FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /app
COPY src/FluxoCaixa/FluxoCaixa.csproj src/FluxoCaixa/packages.lock.json ./
RUN dotnet restore --locked-mode
COPY src/FluxoCaixa/ ./
RUN dotnet publish -c Release --no-restore -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out/ ./
USER $APP_UID
ENTRYPOINT ["dotnet", "FluxoCaixa.dll"]
CMD ["ledger"]
