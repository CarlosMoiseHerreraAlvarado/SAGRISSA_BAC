/***************************************************************************************************
 * SAGRISA - UNIFICACION DE TABLAS Y VISTAS DE [Movil] (CORTE DICIEMBRE 2026)
 * Motor:   Microsoft SQL Server (Nivel de compatibilidad 130 / SQL Server 2016+)
 * Base:    [Movil]
 * Fuente:  Respaldo oficial MovilDiciembre.bak (2026-12-02 17:26, SRV-SAGRISAGP\SAGRISA)
 *
 * PROPOSITO:
 * Incorporar de manera 100% aditiva y no destructiva (sin sentencias DROP TABLE) las 9 tablas y
 * 3 vistas nuevas introducidas en la unificación de bases de SAGRISA:
 *   - Módulo de cobros y evidencias (CalenReportCobros*, CalenReportFacturas*, CalenlEvidenciaCobrosFactura)
 *   - Correlativos de aplicaciones (CorrelativosApp)
 *   - Catálogos operativos limpios (SAGCorreoCliente_Data, SAGSaldosFacturas_Data, VendedoresCodEmpleado_Data)
 *   - Vistas de consulta (dbo.SAGCorreoCliente, dbo.SAGSaldosFacturas, dbo.VendedoresCodEmpleado)
 ***************************************************************************************************/

USE [Movil];
GO

SET NOCOUNT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

-- =================================================================================================
-- 1. EVIDENCIAS Y REPORTES DE COBROS (CalenReport* / CalenlEvidenciaCobrosFactura)
-- =================================================================================================
IF OBJECT_ID(N'dbo.CalenlEvidenciaCobrosFactura', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CalenlEvidenciaCobrosFactura (
        Correlativo         varchar(50)     NULL,
        RutaEvidencia       varchar(500)    NULL,
        IdentificadorPago   varchar(50)     NULL
    );
END;
GO

IF OBJECT_ID(N'dbo.CalenReportCobros', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CalenReportCobros (
        Correlativo         varchar(50)     NULL,
        NombreCliente       varchar(100)    NULL,
        CodigoCliente       varchar(50)     NULL,
        Fecha               date            NULL,
        Montototal          varchar(10)     NULL,
        MontoLetras         varchar(500)    NULL,
        Estado              varchar(25)     NULL,
        Observaciones       varchar(500)    NULL,
        CodigoVendedor      varchar(50)     NULL,
        Firma               varbinary(max)  NULL,
        Latitud             varchar(50)     NULL,
        Longitud            varchar(50)     NULL,
        FirmaVendedor       varbinary(max)  NULL,
        Macro               varchar(2)      NULL,
        Correo              varchar(150)    NULL,
        CodigoMot           varchar(50)     NULL
    );
END;
GO

IF OBJECT_ID(N'dbo.CalenReportCobrosHistorico', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CalenReportCobrosHistorico (
        Correlativo             varchar(50)     NULL,
        NombreCliente           varchar(100)    NULL,
        CodigoCliente           varchar(50)     NULL,
        Fecha                   date            NULL,
        Montototal              varchar(10)     NULL,
        MontoLetras             varchar(500)    NULL,
        Estado                  varchar(25)     NULL,
        Observaciones           varchar(500)    NULL,
        CodigoVendedor          varchar(50)     NULL,
        Firma                   varbinary(max)  NULL,
        Latitud                 varchar(50)     NULL,
        Longitud                varchar(50)     NULL,
        FirmaVendedor           varbinary(max)  NULL,
        Macro                   varchar(2)      NULL,
        Correo                  varchar(150)    NULL,
        CodigoMot               varchar(50)     NULL,
        FechaIngresoHistorico   datetime2(0)    NOT NULL
    );
END;
GO

IF OBJECT_ID(N'dbo.CalenReportFacturas', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CalenReportFacturas (
        Correlativo     varchar(50)     NULL,
        Factura         varchar(100)    NULL,
        CodigoCliente   varchar(50)     NULL,
        SaldoI          decimal(18,2)   NULL,
        MontoAbono      decimal(18,2)   NULL,
        SaldoFactura    decimal(18,2)   NULL,
        Banco           varchar(25)     NULL,
        Estado          varchar(25)     NULL,
        Tipo            varchar(50)     NULL,
        Posicion        int             NULL,
        NCheque         int             NULL,
        BancoEnvio      varchar(50)     NULL,
        Identificador   varchar(100)    NULL,
        NTarjeta        int             NULL
    );
END;
GO

IF OBJECT_ID(N'dbo.CalenReportFacturasHistorico', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CalenReportFacturasHistorico (
        Correlativo     varchar(50)     NULL,
        Factura         varchar(100)    NULL,
        CodigoCliente   varchar(50)     NULL,
        SaldoI          decimal(18,2)   NULL,
        MontoAbono      decimal(18,2)   NULL,
        SaldoFactura    decimal(18,2)   NULL,
        Banco           varchar(25)     NULL,
        Estado          varchar(25)     NULL,
        Tipo            varchar(50)     NULL,
        Posicion        int             NULL,
        NCheque         int             NULL,
        BancoEnvio      varchar(50)     NULL,
        Identificador   varchar(100)    NULL,
        NTarjeta        int             NULL
    );
END;
GO

-- =================================================================================================
-- 2. CORRELATIVOS DE APLICACIONES (CorrelativosApp)
-- =================================================================================================
IF OBJECT_ID(N'dbo.CorrelativosApp', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CorrelativosApp (
        Correlativo     varchar(50)     NOT NULL,
        App             varchar(50)     NOT NULL
    );
END;
GO

-- =================================================================================================
-- 3. TABLAS Y VISTAS OPERATIVAS DE CLIENTES, SALDOS Y VENDEDORES
-- =================================================================================================
IF OBJECT_ID(N'dbo.SAGCorreoCliente_Data', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.SAGCorreoCliente_Data (
        CUSTNMBR        char(15)        NOT NULL,
        CUSTNAME        char(65)        NOT NULL,
        Correo          nvarchar(100)   NULL,
        ADDRESS1        char(61)        NOT NULL,
        SLPRSNID        char(15)        NOT NULL,
        ClaseCliente    char(15)        NOT NULL
    );
END;
GO

IF OBJECT_ID(N'dbo.SAGSaldosFacturas_Data', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.SAGSaldosFacturas_Data (
        CodigoCliente   char(15)        NOT NULL,
        NombreCliente   char(65)        NOT NULL,
        Factura         char(21)        NOT NULL,
        FechaVence      datetime        NOT NULL,
        Saldo           numeric(38,5)   NULL,
        Dias            int             NULL,
        Vendedor        char(15)        NOT NULL,
        Descripcion     varchar(16)     NULL,
        TipoPago        char(21)        NOT NULL
    );
END;
GO

IF OBJECT_ID(N'dbo.VendedoresCodEmpleado_Data', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.VendedoresCodEmpleado_Data (
        pin             nchar(10)       NULL,
        Nombre          nchar(60)       NULL,
        Division        nchar(30)       NULL,
        Pais            nchar(30)       NULL,
        CodVendedor     nchar(15)       NULL,
        Cargo           nchar(10)       NULL,
        email           nchar(60)       NULL
    );
END;
GO

CREATE OR ALTER VIEW [dbo].[SAGCorreoCliente]
AS
SELECT
    CUSTNMBR,
    CUSTNAME,
    Correo,
    ADDRESS1,
    SLPRSNID,
    ClaseCliente
FROM [dbo].[SAGCorreoCliente_Data];
GO

CREATE OR ALTER VIEW [dbo].[SAGSaldosFacturas]
AS
SELECT
    CodigoCliente,
    NombreCliente,
    Factura,
    FechaVence,
    Saldo,
    Dias,
    Vendedor,
    Descripcion,
    TipoPago
FROM [dbo].[SAGSaldosFacturas_Data];
GO

CREATE OR ALTER VIEW [dbo].[VendedoresCodEmpleado]
AS
SELECT
    pin,
    Nombre,
    Division,
    Pais,
    CodVendedor,
    Cargo,
    email
FROM [dbo].[VendedoresCodEmpleado_Data];
GO
