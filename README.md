# SAGRISA API (.NET 10 LTS)

API REST de la plataforma comercial SAGRISA conectada directamente a SQL Server nativo (operación **0 % DDL**) y Azure Table Storage (`SagrisaPwaMetadata`).

## Requisitos
- `.NET 10 SDK` (`global.json` fija `10.0.100`, `rollForward: latestFeature`)
- SQL Server (producción/staging) y Azure Table Storage (o Azurite en desarrollo)

## Ejecución y pruebas locales
```bash
dotnet test Sagrisa.sln
dotnet build Sagrisa.API/Sagrisa.API.csproj -c Release
dotnet run --project Sagrisa.API/Sagrisa.API.csproj
```

## Publicación / Contenedor
- **App Service (.NET 10 LTS):** `dotnet publish Sagrisa.API/Sagrisa.API.csproj -c Release -o out`
- **Contenedor Linux (`Dockerfile`):** expone puerto `8080` (`ASPNETCORE_HTTP_PORTS=8080`, usuario no-root `$APP_UID`).

## Variables requeridas fuera de `Development`
- `ASPNETCORE_ENVIRONMENT=Production`
- `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`
- `Database__Provider=SqlServer`
- `ConnectionStrings__SqlServer` *(Key Vault)*
- `JwtSettings__SecretKey` *(mín. 32 caracteres, Key Vault)*, `JwtSettings__Issuer`, `JwtSettings__Audience`
- `Cors__AllowedOrigins__0` *(origen HTTPS de la PWA)*
- `PwaStorage__ConnectionString` *(Key Vault)* y `PwaStorage__TableName=SagrisaPwaMetadata`
- `Swagger__Enabled=false`
- `MicrosoftGraph__Enabled` / `Microsoft365__Graph__*` / `Microsoft365__Outlook__*` *(habilitar únicamente tras detener el SQL Agent Job)*
