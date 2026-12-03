# ==========================================
# STAGE 1: BUILD
# ==========================================
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build

WORKDIR /src

COPY ["PdfStudioApi.csproj", "./"]

RUN dotnet restore "PdfStudioApi.csproj"

COPY . .

RUN dotnet publish "PdfStudioApi.csproj" \
    -c Release \
    -o /app/publish \
    --no-restore


# ==========================================
# STAGE 2: RUNTIME
# ==========================================
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final

WORKDIR /app

COPY --from=build /app/publish .
RUN mkdir -p uploadPPT uploadDOC convertedPDF && chown -R $APP_UID /app

ENV ASPNETCORE_HTTP_PORTS=8080
ENV ASPNETCORE_ENVIRONMENT=Production

EXPOSE 8080

USER $APP_UID

ENTRYPOINT ["dotnet", "PdfStudioApi.dll"]