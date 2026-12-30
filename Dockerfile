# ==========================================
# STAGE 1: BUILD
# ==========================================
FROM mcr.microsoft.com/dotnet/sdk:10.0.300@sha256:c0790639332692a0d56cdd81ed581cfd24d040d9839764c138994866df89a3b6 AS build

WORKDIR /src

COPY ["PdfStudioApi.csproj", "./"]
COPY ["packages.lock.json", "./"]

RUN dotnet restore "PdfStudioApi.csproj" --locked-mode

COPY . .

RUN dotnet publish "PdfStudioApi.csproj" \
    -c Release \
    -o /app/publish \
    --no-restore


# ==========================================
# STAGE 2: RUNTIME
# ==========================================
FROM mcr.microsoft.com/dotnet/aspnet:10.0.8@sha256:8c0b6857eab7b2aa57884c839bf4678414606bd7d17370f18a842ac5cf414711 AS final

WORKDIR /app

COPY --from=build /app/publish .
RUN mkdir -p uploadPPT uploadDOC convertedPDF && chown -R $APP_UID /app

ENV ASPNETCORE_HTTP_PORTS=8080
ENV ASPNETCORE_ENVIRONMENT=Production

EXPOSE 8080

USER $APP_UID

ENTRYPOINT ["dotnet", "PdfStudioApi.dll"]
