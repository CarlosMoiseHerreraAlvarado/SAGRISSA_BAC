-- Script SOLO PARA ENTORNO LOCAL (localhost\SQLEXPRESS)
-- Crea bases locales espejo GPSAG, NUTGT y DESARROLLOWEB usando los contratos exactos
-- de las vistas de Movil, pobladas en solo lectura desde datos reales de Movil.
-- NO modifica nada dentro de dbo de [Movil].
SET NOCOUNT ON;
GO

IF DB_ID(N'GPSAG') IS NOT NULL BEGIN ALTER DATABASE [GPSAG] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [GPSAG]; END
IF DB_ID(N'NUTGT') IS NOT NULL BEGIN ALTER DATABASE [NUTGT] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [NUTGT]; END
IF DB_ID(N'DESARROLLOWEB') IS NOT NULL BEGIN ALTER DATABASE [DESARROLLOWEB] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [DESARROLLOWEB]; END
GO
CREATE DATABASE [GPSAG] COLLATE SQL_Latin1_General_CP1_CI_AS;
CREATE DATABASE [NUTGT] COLLATE SQL_Latin1_General_CP1_CI_AS;
CREATE DATABASE [DESARROLLOWEB] COLLATE SQL_Latin1_General_CP1_CI_AS;
GO

/* ============================================================
   1. GPSAG (El Salvador + Tablas compartidas de Ventas Regionales)
   ============================================================ */
USE [GPSAG];
GO
IF OBJECT_ID(N'dbo.RM00101', N'U') IS NOT NULL DROP TABLE dbo.RM00101;
IF OBJECT_ID(N'dbo.SY01200', N'U') IS NOT NULL DROP TABLE dbo.SY01200;
IF OBJECT_ID(N'dbo.IV00101', N'U') IS NOT NULL DROP TABLE dbo.IV00101;
IF OBJECT_ID(N'dbo.IV00102', N'U') IS NOT NULL DROP TABLE dbo.IV00102;
IF OBJECT_ID(N'dbo.IV00105', N'U') IS NOT NULL DROP TABLE dbo.IV00105;
IF OBJECT_ID(N'dbo.IV00300', N'U') IS NOT NULL DROP TABLE dbo.IV00300;
IF OBJECT_ID(N'dbo.SAGPreciosUltimos', N'U') IS NOT NULL DROP TABLE dbo.SAGPreciosUltimos;
IF OBJECT_ID(N'dbo.RM20101', N'U') IS NOT NULL DROP TABLE dbo.RM20101;
IF OBJECT_ID(N'dbo.[SAG_SaldosFacturas>0]', N'U') IS NOT NULL DROP TABLE dbo.[SAG_SaldosFacturas>0];
IF OBJECT_ID(N'dbo.SAGFacturasHApp', N'U') IS NOT NULL DROP TABLE dbo.SAGFacturasHApp;
IF OBJECT_ID(N'dbo.SAGDirecciones', N'U') IS NOT NULL DROP TABLE dbo.SAGDirecciones;
IF OBJECT_ID(N'dbo.IV40400', N'U') IS NOT NULL DROP TABLE dbo.IV40400;
IF OBJECT_ID(N'dbo.RM00201', N'U') IS NOT NULL DROP TABLE dbo.RM00201;
IF OBJECT_ID(N'dbo.SAGCorreoCliente', N'U') IS NOT NULL DROP TABLE dbo.SAGCorreoCliente;
IF OBJECT_ID(N'dbo.SAGVentasRegionalesConPresupuestosMovil', N'U') IS NOT NULL DROP TABLE dbo.SAGVentasRegionalesConPresupuestosMovil;
IF OBJECT_ID(N'dbo.SAGVentasRegionalesConPresupuestos', N'U') IS NOT NULL DROP TABLE dbo.SAGVentasRegionalesConPresupuestos;
IF OBJECT_ID(N'dbo.SAGTProyeccionCobrosMeta', N'U') IS NOT NULL DROP TABLE dbo.SAGTProyeccionCobrosMeta;
IF OBJECT_ID(N'dbo.SAGCobrosXVendedorMovil', N'U') IS NOT NULL DROP TABLE dbo.SAGCobrosXVendedorMovil;
GO

CREATE TABLE dbo.RM00101 (
    CUSTNMBR char(15) NOT NULL PRIMARY KEY,
    CUSTNAME char(65) NOT NULL,
    CUSTCLAS char(15) NOT NULL,
    SLPRSNID char(15) NOT NULL,
    CITY     char(35) NOT NULL,
    PYMTRMID char(21) NOT NULL,
    INACTIVE tinyint  NOT NULL DEFAULT 0,
    HOLD     tinyint  NOT NULL DEFAULT 0,
    PRCLEVEL char(11) NOT NULL DEFAULT 'PLINEA',
    CRLMTAMT numeric(19,5) NOT NULL DEFAULT 15000,
    ADRSCODE char(15) NOT NULL DEFAULT 'PRIMARY'
);

CREATE TABLE dbo.SY01200 (
    Master_Type char(3) NOT NULL,
    Master_ID   char(21) NOT NULL,
    ADRSCODE    char(15) NOT NULL,
    INET1       varchar(201) NULL
);

CREATE TABLE dbo.IV00101 (
    ITEMNMBR char(31) NOT NULL PRIMARY KEY,
    ITEMDESC char(101) NOT NULL,
    ITMCLSCD char(11) NOT NULL DEFAULT 'GEN',
    CURRCOST numeric(19,5) NOT NULL DEFAULT 0,
    ITEMSHWT int NOT NULL DEFAULT 100,
    DECPLCUR smallint NOT NULL DEFAULT 3
);

CREATE TABLE dbo.IV00102 (
    ITEMNMBR char(31) NOT NULL,
    LOCNCODE char(11) NOT NULL,
    QTYONHND numeric(19,5) NOT NULL,
    ATYALLOC numeric(19,5) NOT NULL DEFAULT 0
);

CREATE TABLE dbo.IV00105 (
    ITEMNMBR char(31) NOT NULL PRIMARY KEY,
    LISTPRCE numeric(19,5) NOT NULL
);

CREATE TABLE dbo.IV00300 (
    ITEMNMBR char(31) NOT NULL,
    LOCNCODE char(11) NOT NULL,
    LOTNUMBR char(21) NOT NULL,
    QTYRECVD numeric(19,5) NOT NULL,
    QTYSOLD  numeric(19,5) NOT NULL DEFAULT 0,
    ATYALLOC numeric(19,5) NOT NULL DEFAULT 0,
    EXPNDATE datetime NOT NULL
);

CREATE TABLE dbo.SAGPreciosUltimos (
    ITEMNMBR char(31) NOT NULL PRIMARY KEY,
    PMinimo  numeric(19,5) NOT NULL
);

CREATE TABLE dbo.RM20101 (
    CUSTNMBR char(15) NOT NULL,
    DOCNUMBR char(21) NOT NULL,
    DUEDATE  datetime NOT NULL,
    SLPRSNID char(15) NOT NULL
);

CREATE TABLE dbo.[SAG_SaldosFacturas>0] (
    CUSTNMBR char(15) NOT NULL,
    FAC      char(21) NOT NULL,
    Saldo    numeric(19,5) NOT NULL
);

CREATE TABLE dbo.SAGFacturasHApp (
    TipoDoc       varchar(10) NOT NULL,
    Documento     char(21) NOT NULL,
    FechaDoc      datetime NOT NULL,
    Mes           int NOT NULL,
    [Año]         int NOT NULL,
    [División]    varchar(30) NOT NULL,
    IdProducto    char(31) NOT NULL,
    Producto      char(101) NOT NULL,
    Cantidad      numeric(19,5) NOT NULL,
    PrecioU       numeric(19,5) NOT NULL,
    TotalPrecio   numeric(19,5) NOT NULL,
    NombreCliente char(65) NOT NULL,
    CodCliente    char(15) NOT NULL
);

CREATE TABLE dbo.SAGDirecciones (
    CodCliente   char(15) NOT NULL,
    CodDireccion char(15) NOT NULL,
    Dir1         varchar(100) NULL,
    Dir2         varchar(100) NULL,
    Dir3         varchar(100) NULL
);

CREATE TABLE dbo.IV40400 (
    ITMCLSCD char(11) NOT NULL PRIMARY KEY,
    ITMCLSDC char(31) NOT NULL
);

CREATE TABLE dbo.RM00201 (
    CLASSID  char(15) NOT NULL PRIMARY KEY,
    CLASDSCR char(31) NOT NULL
);

CREATE TABLE dbo.SAGCorreoCliente (
    CUSTNMBR     char(15) NOT NULL,
    CUSTNAME     char(65) NOT NULL,
    Correo       varchar(200) NULL,
    CodGiro      char(15) NULL,
    Giro         varchar(100) NULL,
    ClaseCliente char(31) NULL
);

CREATE TABLE dbo.SAGVentasRegionalesConPresupuestosMovil (
    PAIS        nvarchar(30) NOT NULL,
    ANO         int NOT NULL,
    MES         int NOT NULL,
    DIVISION    nvarchar(30) NOT NULL,
    Monto       numeric(19,5) NOT NULL,
    PRESUPUESTO numeric(19,5) NOT NULL,
    TIPO        varchar(10) NOT NULL,
    MontoLocal  numeric(19,5) NOT NULL,
    DEX_ROW_ID  int IDENTITY(1,1) PRIMARY KEY,
    VENDEDOR    varchar(20) NOT NULL,
    Factura     varchar(25) NOT NULL
);

CREATE TABLE dbo.SAGVentasRegionalesConPresupuestos (
    PAIS        nvarchar(30) NOT NULL,
    ANO         int NOT NULL,
    MES         int NOT NULL,
    DIVISION    nvarchar(30) NOT NULL,
    MONTO       numeric(19,5) NOT NULL,
    PRESUPUESTO numeric(19,5) NOT NULL,
    TIPO        varchar(10) NOT NULL,
    MontoLocal  numeric(19,5) NOT NULL,
    DEX_ROW_ID  int IDENTITY(1,1) PRIMARY KEY,
    Vendedor    varchar(20) NOT NULL,
    Factura     varchar(25) NOT NULL
);

CREATE TABLE dbo.SAGTProyeccionCobrosMeta (
    IdVendedor varchar(20) NOT NULL,
    Mes        int NOT NULL,
    [Año]      int NOT NULL,
    Meta       numeric(19,5) NOT NULL
);

CREATE TABLE dbo.SAGCobrosXVendedorMovil (
    Ano        int NOT NULL,
    MES        int NOT NULL,
    Vendedor   varchar(20) NOT NULL,
    TotalCobro numeric(19,5) NOT NULL
);
GO

-- Poblar GPSAG con clientes, productos, facturas y metas reales desde Movil (El Salvador)
;WITH CliSrc AS (
    SELECT
        LEFT(LTRIM(RTRIM(CodCliente)), 15) AS CodCliente,
        MAX(NULLIF(LTRIM(RTRIM(NomCliente)), '')) AS NomCliente,
        MAX(NULLIF(LTRIM(RTRIM(Vendedor)), '')) AS Vendedor,
        MAX(NULLIF(LTRIM(RTRIM(TCredito)), '')) AS TCredito
    FROM (
        SELECT CodCliente, NomCliente, SLPRSNID AS Vendedor, TCredito
        FROM Movil.dbo.SAGSaldosCXCMovilSV
        WHERE RTRIM(ISNULL(Pais, 'SV')) = 'SV' OR UPPER(LTRIM(RTRIM(CodCliente))) LIKE 'SV%'
        UNION ALL
        SELECT h.CodCliente, NULL AS NomCliente, h.CodVendedor AS Vendedor, h.Tpago AS TCredito
        FROM Movil.dbo.PedidoEncabezadoH h
        WHERE h.FechaPedido >= '2025-01-01'
          AND (UPPER(LTRIM(RTRIM(h.CodCliente))) LIKE 'SV%' OR UPPER(LTRIM(RTRIM(h.CodVendedor))) LIKE 'SV%')
    ) s
    WHERE NULLIF(LTRIM(RTRIM(CodCliente)), '') IS NOT NULL
    GROUP BY LEFT(LTRIM(RTRIM(CodCliente)), 15)
)
INSERT INTO dbo.RM00101 (CUSTNMBR, CUSTNAME, CUSTCLAS, SLPRSNID, CITY, PYMTRMID, INACTIVE, HOLD, PRCLEVEL, CRLMTAMT, ADRSCODE)
SELECT
    CodCliente,
    LEFT(COALESCE(NomCliente, 'CLIENTE ' + CodCliente), 65),
    'VET',
    LEFT(COALESCE(Vendedor, 'SVWLOBO'), 15),
    'SAN SALVADOR',
    LEFT(COALESCE(TCredito, 'CREDITO 30 DIAS'), 21),
    0, 0, 'PLINEA', 25000, 'PRIMARY'
FROM CliSrc;

INSERT INTO dbo.SY01200 (Master_Type, Master_ID, ADRSCODE, INET1)
SELECT 'CUS', c.CUSTNMBR, 'PRIMARY',
       COALESCE(NULLIF(LTRIM(RTRIM(w.Correo)), ''), LOWER(LTRIM(RTRIM(c.CUSTNMBR))) + '@cliente.sagrisa.sv')
FROM dbo.RM00101 c
LEFT JOIN Movil.dbo.WS_Cliente w ON LTRIM(RTRIM(w.CodCliente)) = LTRIM(RTRIM(c.CUSTNMBR));

INSERT INTO dbo.SAGDirecciones (CodCliente, CodDireccion, Dir1, Dir2, Dir3)
SELECT CUSTNMBR, 'PRIMARY', 'DIRECCION PRINCIPAL ' + RTRIM(CUSTNMBR), 'SAN SALVADOR', 'EL SALVADOR'
FROM dbo.RM00101;

-- Productos reales SV tomados de PedidoDetalleH (2025-2026) excluyendo codigos de descuento/clase bloqueados
;WITH ProdSrc AS (
    SELECT
        LEFT(LTRIM(RTRIM(d.CodProducto)), 31) AS CodProducto,
        MAX(LEFT(LTRIM(RTRIM(d.NomProducto)), 101)) AS NomProducto,
        MAX(CASE WHEN d.PrecioUnitario > 0 THEN CAST(d.PrecioUnitario AS numeric(19,5)) ELSE 15.00 END) AS Precio
    FROM Movil.dbo.PedidoDetalleH d
    JOIN Movil.dbo.PedidoEncabezadoH h ON h.NumPedido = d.NumPedido
    WHERE h.FechaPedido >= '2025-06-01'
      AND (UPPER(LTRIM(RTRIM(h.CodVendedor))) LIKE 'SV%' OR UPPER(LTRIM(RTRIM(h.Pais))) LIKE '%SALV%')
      AND NULLIF(LTRIM(RTRIM(d.CodProducto)), '') IS NOT NULL
      AND NULLIF(LTRIM(RTRIM(d.NomProducto)), '') IS NOT NULL
      AND UPPER(LTRIM(RTRIM(d.CodProducto))) NOT LIKE 'C%'
      AND UPPER(LTRIM(RTRIM(d.CodProducto))) NOT LIKE 'D%'
      AND UPPER(LTRIM(RTRIM(d.CodProducto))) NOT LIKE 'AMERE%'
      AND UPPER(LTRIM(RTRIM(d.CodProducto))) NOT LIKE 'VMERE%'
      AND NOT EXISTS (SELECT 1 FROM Movil.dbo.SAGProductosDescuentos sd WHERE LTRIM(RTRIM(sd.CodProducto)) = LTRIM(RTRIM(d.CodProducto)))
    GROUP BY LEFT(LTRIM(RTRIM(d.CodProducto)), 31)
)
INSERT INTO dbo.IV00101 (ITEMNMBR, ITEMDESC, ITMCLSCD, CURRCOST)
SELECT TOP (500) CodProducto, NomProducto, 'GEN', CAST(Precio * 0.70 AS numeric(19,5))
FROM ProdSrc
ORDER BY CodProducto;

INSERT INTO dbo.IV00105 (ITEMNMBR, LISTPRCE)
SELECT i.ITEMNMBR, CAST(CASE WHEN i.CURRCOST > 0 THEN ROUND(i.CURRCOST / 0.70, 2) ELSE 15.00 END AS numeric(19,5))
FROM dbo.IV00101 i;

INSERT INTO dbo.SAGPreciosUltimos (ITEMNMBR, PMinimo)
SELECT p.ITEMNMBR, CAST(ROUND(p.LISTPRCE * 0.85, 2) AS numeric(19,5))
FROM dbo.IV00105 p;

-- Existencias SV en CENTRAL y PLAGUNA
INSERT INTO dbo.IV00102 (ITEMNMBR, LOCNCODE, QTYONHND, ATYALLOC)
SELECT ITEMNMBR, 'CENTRAL', 250, 0 FROM dbo.IV00101
UNION ALL
SELECT ITEMNMBR, 'PLAGUNA', 120, 0 FROM dbo.IV00101;

-- Lotes vigentes SV
INSERT INTO dbo.IV00300 (ITEMNMBR, LOCNCODE, LOTNUMBR, QTYRECVD, QTYSOLD, ATYALLOC, EXPNDATE)
SELECT ITEMNMBR, 'CENTRAL', 'LOT-' + LEFT(LTRIM(RTRIM(ITEMNMBR)), 12), 250, 0, 0, DATEADD(MONTH, 14, GETDATE())
FROM dbo.IV00101;

-- Facturas SV en historial + alerta 4 dias
INSERT INTO dbo.SAGFacturasHApp (TipoDoc, Documento, FechaDoc, Mes, [Año], [División], IdProducto, Producto, Cantidad, PrecioU, TotalPrecio, NombreCliente, CodCliente)
SELECT TOP (1000)
    'FAC',
    'FA-' + CONVERT(varchar(18), d.NumPedido),
    ISNULL(h.FechaPedido, GETDATE()),
    MONTH(ISNULL(h.FechaPedido, GETDATE())),
    YEAR(ISNULL(h.FechaPedido, GETDATE())),
    'VETERINARIA',
    LEFT(LTRIM(RTRIM(d.CodProducto)), 31),
    LEFT(LTRIM(RTRIM(d.NomProducto)), 101),
    d.Cantidad,
    d.PrecioUnitario,
    d.PrecioTotal,
    LEFT(COALESCE(r.CUSTNAME, d.CodCliente), 65),
    LEFT(LTRIM(RTRIM(d.CodCliente)), 15)
FROM Movil.dbo.PedidoDetalleH d
JOIN Movil.dbo.PedidoEncabezadoH h ON h.NumPedido = d.NumPedido
LEFT JOIN dbo.RM00101 r ON LTRIM(RTRIM(r.CUSTNMBR)) = LTRIM(RTRIM(d.CodCliente))
WHERE h.FechaPedido >= '2026-01-01'
  AND UPPER(LTRIM(RTRIM(h.CodVendedor))) LIKE 'SV%';

-- Metas de Ventas (SV y GT) y Cobros (SV) para el ano y mes actual
DECLARE @Yr int = YEAR(GETDATE());
DECLARE @Mo int = MONTH(GETDATE());

INSERT INTO dbo.SAGVentasRegionalesConPresupuestosMovil (PAIS, ANO, MES, DIVISION, Monto, PRESUPUESTO, TIPO, MontoLocal, VENDEDOR, Factura)
SELECT
    N'EL SALVADOR',
    @Yr,
    @Mo,
    CASE LEFT(UPPER(LTRIM(RTRIM(ISNULL(u.Division, 'V')))), 1)
        WHEN 'A' THEN N'A' WHEN 'I' THEN N'I' WHEN 'P' THEN N'P' WHEN 'T' THEN N'T' ELSE N'V' END,
    18500.00, 0, 'VEN', 18500.00, LTRIM(RTRIM(u.CodVendedor)), 'FA-META-1'
FROM Movil.dbo.UsuariosMovil u
WHERE UPPER(LTRIM(RTRIM(ISNULL(u.Pais, '')))) LIKE '%SALV%' AND NULLIF(LTRIM(RTRIM(u.CodVendedor)), '') IS NOT NULL
UNION ALL
SELECT
    N'EL SALVADOR',
    @Yr,
    @Mo,
    CASE LEFT(UPPER(LTRIM(RTRIM(ISNULL(u.Division, 'V')))), 1)
        WHEN 'A' THEN N'A' WHEN 'I' THEN N'I' WHEN 'P' THEN N'P' WHEN 'T' THEN N'T' ELSE N'V' END,
    0, 25000.00, 'PRE', 25000.00, LTRIM(RTRIM(u.CodVendedor)), 'PRE-META-1'
FROM Movil.dbo.UsuariosMovil u
WHERE UPPER(LTRIM(RTRIM(ISNULL(u.Pais, '')))) LIKE '%SALV%' AND NULLIF(LTRIM(RTRIM(u.CodVendedor)), '') IS NOT NULL;

INSERT INTO dbo.SAGVentasRegionalesConPresupuestos (PAIS, ANO, MES, DIVISION, MONTO, PRESUPUESTO, TIPO, MontoLocal, Vendedor, Factura)
SELECT
    N'GUATEMALA',
    @Yr,
    @Mo,
    CASE LEFT(UPPER(LTRIM(RTRIM(ISNULL(u.Division, 'V')))), 1)
        WHEN 'A' THEN N'A' WHEN 'I' THEN N'I' WHEN 'P' THEN N'P' WHEN 'T' THEN N'T' ELSE N'V' END,
    2500.00, 0, 'VEN', 20000.00, LTRIM(RTRIM(u.CodVendedor)), 'FAGT-META-1'
FROM Movil.dbo.UsuariosMovil u
WHERE UPPER(LTRIM(RTRIM(ISNULL(u.Pais, '')))) LIKE '%GUAT%' AND NULLIF(LTRIM(RTRIM(u.CodVendedor)), '') IS NOT NULL
UNION ALL
SELECT
    N'GUATEMALA',
    @Yr,
    @Mo,
    CASE LEFT(UPPER(LTRIM(RTRIM(ISNULL(u.Division, 'V')))), 1)
        WHEN 'A' THEN N'A' WHEN 'I' THEN N'I' WHEN 'P' THEN N'P' WHEN 'T' THEN N'T' ELSE N'V' END,
    0, 3500.00, 'PRE', 28000.00, LTRIM(RTRIM(u.CodVendedor)), 'PREGT-META-1'
FROM Movil.dbo.UsuariosMovil u
WHERE UPPER(LTRIM(RTRIM(ISNULL(u.Pais, '')))) LIKE '%GUAT%' AND NULLIF(LTRIM(RTRIM(u.CodVendedor)), '') IS NOT NULL;

INSERT INTO dbo.SAGTProyeccionCobrosMeta (IdVendedor, Mes, [Año], Meta)
SELECT LTRIM(RTRIM(CodVendedor)), @Mo, @Yr, 18000.00
FROM Movil.dbo.UsuariosMovil
WHERE UPPER(LTRIM(RTRIM(ISNULL(Pais, '')))) LIKE '%SALV%' AND NULLIF(LTRIM(RTRIM(CodVendedor)), '') IS NOT NULL;

INSERT INTO dbo.SAGCobrosXVendedorMovil (Ano, MES, Vendedor, TotalCobro)
SELECT @Yr, @Mo, LTRIM(RTRIM(CodVendedor)), 12450.00
FROM Movil.dbo.UsuariosMovil
WHERE UPPER(LTRIM(RTRIM(ISNULL(Pais, '')))) LIKE '%SALV%' AND NULLIF(LTRIM(RTRIM(CodVendedor)), '') IS NOT NULL;
GO

/* ============================================================
   2. NUTGT (Guatemala)
   ============================================================ */
USE [NUTGT];
GO
IF OBJECT_ID(N'dbo.RM00101', N'U') IS NOT NULL DROP TABLE dbo.RM00101;
IF OBJECT_ID(N'dbo.SY01200', N'U') IS NOT NULL DROP TABLE dbo.SY01200;
IF OBJECT_ID(N'dbo.IV00101', N'U') IS NOT NULL DROP TABLE dbo.IV00101;
IF OBJECT_ID(N'dbo.IV00102', N'U') IS NOT NULL DROP TABLE dbo.IV00102;
IF OBJECT_ID(N'dbo.IV00105', N'U') IS NOT NULL DROP TABLE dbo.IV00105;
IF OBJECT_ID(N'dbo.IV00300', N'U') IS NOT NULL DROP TABLE dbo.IV00300;
IF OBJECT_ID(N'dbo.SAGPreciosUltimos', N'U') IS NOT NULL DROP TABLE dbo.SAGPreciosUltimos;
IF OBJECT_ID(N'dbo.RM20101', N'U') IS NOT NULL DROP TABLE dbo.RM20101;
IF OBJECT_ID(N'dbo.[SAG_SaldosFacturas>0]', N'U') IS NOT NULL DROP TABLE dbo.[SAG_SaldosFacturas>0];
IF OBJECT_ID(N'dbo.SAGFacturasHApp', N'U') IS NOT NULL DROP TABLE dbo.SAGFacturasHApp;
IF OBJECT_ID(N'dbo.SAGDirecciones', N'U') IS NOT NULL DROP TABLE dbo.SAGDirecciones;
IF OBJECT_ID(N'dbo.IV40400', N'U') IS NOT NULL DROP TABLE dbo.IV40400;
IF OBJECT_ID(N'dbo.SAGTProyecCobrosC', N'U') IS NOT NULL DROP TABLE dbo.SAGTProyecCobrosC;
IF OBJECT_ID(N'dbo.SAGCobrosXVendedorMovil', N'U') IS NOT NULL DROP TABLE dbo.SAGCobrosXVendedorMovil;
GO

CREATE TABLE dbo.RM00101 (
    CUSTNMBR char(15) NOT NULL PRIMARY KEY,
    CUSTNAME char(65) NOT NULL,
    CUSTCLAS char(15) NOT NULL,
    SLPRSNID char(15) NOT NULL,
    CITY     char(35) NOT NULL,
    PYMTRMID char(21) NOT NULL,
    INACTIVE tinyint  NOT NULL DEFAULT 0,
    HOLD     tinyint  NOT NULL DEFAULT 0,
    PRCLEVEL char(11) NOT NULL DEFAULT 'PLINEA',
    CRLMTAMT numeric(19,5) NOT NULL DEFAULT 50000,
    ADRSCODE char(15) NOT NULL DEFAULT 'PRIMARY'
);

CREATE TABLE dbo.SY01200 (
    Master_Type char(3) NOT NULL,
    Master_ID   char(21) NOT NULL,
    ADRSCODE    char(15) NOT NULL,
    INET1       varchar(201) NULL
);

CREATE TABLE dbo.IV00101 (
    ITEMNMBR char(31) NOT NULL PRIMARY KEY,
    ITEMDESC char(101) NOT NULL,
    ITMCLSCD char(11) NOT NULL DEFAULT 'GEN',
    CURRCOST numeric(19,5) NOT NULL DEFAULT 0,
    ITEMSHWT int NOT NULL DEFAULT 100,
    DECPLCUR smallint NOT NULL DEFAULT 3
);

CREATE TABLE dbo.IV00102 (
    ITEMNMBR char(31) NOT NULL,
    LOCNCODE char(11) NOT NULL,
    QTYONHND numeric(19,5) NOT NULL,
    ATYALLOC numeric(19,5) NOT NULL DEFAULT 0
);

CREATE TABLE dbo.IV00105 (
    ITEMNMBR char(31) NOT NULL PRIMARY KEY,
    LISTPRCE numeric(19,5) NOT NULL
);

CREATE TABLE dbo.IV00300 (
    ITEMNMBR char(31) NOT NULL,
    LOCNCODE char(11) NOT NULL,
    LOTNUMBR char(21) NOT NULL,
    QTYRECVD numeric(19,5) NOT NULL,
    QTYSOLD  numeric(19,5) NOT NULL DEFAULT 0,
    ATYALLOC numeric(19,5) NOT NULL DEFAULT 0,
    EXPNDATE datetime NOT NULL
);

CREATE TABLE dbo.SAGPreciosUltimos (
    ITEMNMBR char(31) NOT NULL PRIMARY KEY,
    PMinimo  numeric(19,5) NOT NULL
);

CREATE TABLE dbo.RM20101 (
    CUSTNMBR char(15) NOT NULL,
    DOCNUMBR char(21) NOT NULL,
    DUEDATE  datetime NOT NULL,
    SLPRSNID char(15) NOT NULL
);

CREATE TABLE dbo.[SAG_SaldosFacturas>0] (
    CUSTNMBR char(15) NOT NULL,
    FAC      char(21) NOT NULL,
    Saldo    numeric(19,5) NOT NULL
);

CREATE TABLE dbo.SAGFacturasHApp (
    TipoDoc       varchar(10) NOT NULL,
    Documento     char(21) NOT NULL,
    FechaDoc      datetime NOT NULL,
    Mes           int NOT NULL,
    [Año]         int NOT NULL,
    [División]    varchar(30) NOT NULL,
    IdProducto    char(31) NOT NULL,
    Producto      char(101) NOT NULL,
    Cantidad      numeric(19,5) NOT NULL,
    PrecioU       numeric(19,5) NOT NULL,
    TotalPrecio   numeric(19,5) NOT NULL,
    NombreCliente char(65) NOT NULL,
    CodCliente    char(15) NOT NULL
);

CREATE TABLE dbo.SAGDirecciones (
    CodCliente   char(15) NOT NULL,
    CodDireccion char(15) NOT NULL,
    Dir1         varchar(100) NULL,
    Dir2         varchar(100) NULL,
    Dir3         varchar(100) NULL
);

CREATE TABLE dbo.IV40400 (
    ITMCLSCD char(11) NOT NULL PRIMARY KEY,
    ITMCLSDC char(31) NOT NULL
);

CREATE TABLE dbo.SAGTProyecCobrosC (
    IDVENDOR varchar(20) NOT NULL,
    NUMMES   int NOT NULL,
    [YEAR]   int NOT NULL,
    MES      int NOT NULL,
    COBRARA  numeric(19,5) NOT NULL
);

CREATE TABLE dbo.SAGCobrosXVendedorMovil (
    Ano        int NOT NULL,
    MES        int NOT NULL,
    Vendedor   varchar(20) NOT NULL,
    TotalCobro numeric(19,5) NOT NULL
);
GO

;WITH CliGtSrc AS (
    SELECT
        LEFT(LTRIM(RTRIM(CodCliente)), 15) AS CodCliente,
        MAX(NULLIF(LTRIM(RTRIM(NomCliente)), '')) AS NomCliente,
        MAX(NULLIF(LTRIM(RTRIM(Vendedor)), '')) AS Vendedor,
        MAX(NULLIF(LTRIM(RTRIM(TCredito)), '')) AS TCredito
    FROM (
        SELECT CodCliente, NomCliente, SLPRSNID AS Vendedor, TCredito
        FROM Movil.dbo.SAGSaldosCXCMovilSV
        WHERE RTRIM(ISNULL(Pais, '')) = 'GT' OR UPPER(LTRIM(RTRIM(CodCliente))) LIKE 'GT%'
        UNION ALL
        SELECT h.CodCliente, NULL AS NomCliente, h.CodVendedor AS Vendedor, h.Tpago AS TCredito
        FROM Movil.dbo.PedidoEncabezadoH h
        WHERE h.FechaPedido >= '2025-01-01'
          AND (UPPER(LTRIM(RTRIM(h.CodCliente))) LIKE 'GT%' OR UPPER(LTRIM(RTRIM(h.CodVendedor))) LIKE 'GT%')
    ) s
    WHERE NULLIF(LTRIM(RTRIM(CodCliente)), '') IS NOT NULL
    GROUP BY LEFT(LTRIM(RTRIM(CodCliente)), 15)
)
INSERT INTO dbo.RM00101 (CUSTNMBR, CUSTNAME, CUSTCLAS, SLPRSNID, CITY, PYMTRMID, INACTIVE, HOLD, PRCLEVEL, CRLMTAMT, ADRSCODE)
SELECT
    CodCliente,
    LEFT(COALESCE(NomCliente, 'CLIENTE ' + CodCliente), 65),
    'VET',
    LEFT(COALESCE(Vendedor, 'GTARODAS'), 15),
    'GUATEMALA',
    LEFT(COALESCE(TCredito, 'CREDITO 30 DIAS'), 21),
    0, 0, 'PLINEA', 50000, 'PRIMARY'
FROM CliGtSrc;

INSERT INTO dbo.SY01200 (Master_Type, Master_ID, ADRSCODE, INET1)
SELECT 'CUS', CUSTNMBR, 'PRIMARY', LOWER(LTRIM(RTRIM(CUSTNMBR))) + '@cliente.sagrisa.gt'
FROM dbo.RM00101;

;WITH ProdGtSrc AS (
    SELECT
        LEFT(LTRIM(RTRIM(d.CodProducto)), 31) AS CodProducto,
        MAX(LEFT(LTRIM(RTRIM(d.NomProducto)), 101)) AS NomProducto,
        MAX(CASE WHEN d.PrecioUnitario > 0 THEN CAST(d.PrecioUnitario AS numeric(19,5)) ELSE 120.00 END) AS Precio
    FROM Movil.dbo.PedidoDetalleH d
    JOIN Movil.dbo.PedidoEncabezadoH h ON h.NumPedido = d.NumPedido
    WHERE h.FechaPedido >= '2025-06-01'
      AND (UPPER(LTRIM(RTRIM(h.CodVendedor))) LIKE 'GT%' OR UPPER(LTRIM(RTRIM(h.Pais))) LIKE '%GUAT%')
      AND NULLIF(LTRIM(RTRIM(d.CodProducto)), '') IS NOT NULL
      AND NULLIF(LTRIM(RTRIM(d.NomProducto)), '') IS NOT NULL
    GROUP BY LEFT(LTRIM(RTRIM(d.CodProducto)), 31)
)
INSERT INTO dbo.IV00101 (ITEMNMBR, ITEMDESC, ITMCLSCD, CURRCOST)
SELECT TOP (400) CodProducto, NomProducto, 'GEN', CAST(Precio * 0.70 AS numeric(19,5))
FROM ProdGtSrc
ORDER BY CodProducto;

INSERT INTO dbo.IV00105 (ITEMNMBR, LISTPRCE)
SELECT ITEMNMBR, CAST(CASE WHEN CURRCOST > 0 THEN ROUND(CURRCOST / 0.70, 2) ELSE 120.00 END AS numeric(19,5))
FROM dbo.IV00101;

INSERT INTO dbo.SAGPreciosUltimos (ITEMNMBR, PMinimo)
SELECT ITEMNMBR, CAST(ROUND(LISTPRCE * 0.85, 2) AS numeric(19,5))
FROM dbo.IV00105;

INSERT INTO dbo.IV00102 (ITEMNMBR, LOCNCODE, QTYONHND, ATYALLOC)
SELECT ITEMNMBR, 'CENTRAL', 200, 0 FROM dbo.IV00101;

INSERT INTO dbo.IV00300 (ITEMNMBR, LOCNCODE, LOTNUMBR, QTYRECVD, QTYSOLD, ATYALLOC, EXPNDATE)
SELECT ITEMNMBR, 'CENTRAL', 'LOTGT-' + LEFT(LTRIM(RTRIM(ITEMNMBR)), 10), 200, 0, 0, DATEADD(MONTH, 14, GETDATE())
FROM dbo.IV00101;

INSERT INTO dbo.SAGFacturasHApp (TipoDoc, Documento, FechaDoc, Mes, [Año], [División], IdProducto, Producto, Cantidad, PrecioU, TotalPrecio, NombreCliente, CodCliente)
SELECT TOP (800)
    'FAC',
    'FAGT-' + CONVERT(varchar(18), d.NumPedido),
    ISNULL(h.FechaPedido, GETDATE()),
    MONTH(ISNULL(h.FechaPedido, GETDATE())),
    YEAR(ISNULL(h.FechaPedido, GETDATE())),
    'VETERINARIA',
    LEFT(LTRIM(RTRIM(d.CodProducto)), 31),
    LEFT(LTRIM(RTRIM(d.NomProducto)), 101),
    d.Cantidad,
    d.PrecioUnitario,
    d.PrecioTotal,
    LEFT(COALESCE(r.CUSTNAME, d.CodCliente), 65),
    LEFT(LTRIM(RTRIM(d.CodCliente)), 15)
FROM Movil.dbo.PedidoDetalleH d
JOIN Movil.dbo.PedidoEncabezadoH h ON h.NumPedido = d.NumPedido
LEFT JOIN dbo.RM00101 r ON LTRIM(RTRIM(r.CUSTNMBR)) = LTRIM(RTRIM(d.CodCliente))
WHERE h.FechaPedido >= '2026-01-01'
  AND UPPER(LTRIM(RTRIM(h.CodVendedor))) LIKE 'GT%';

DECLARE @YrG int = YEAR(GETDATE());
DECLARE @MoG int = MONTH(GETDATE());

INSERT INTO dbo.SAGTProyecCobrosC (IDVENDOR, NUMMES, [YEAR], MES, COBRARA)
SELECT LTRIM(RTRIM(CodVendedor)), @MoG, @YrG, @MoG, 80000.00
FROM Movil.dbo.UsuariosMovil
WHERE UPPER(LTRIM(RTRIM(ISNULL(Pais, '')))) LIKE '%GUAT%' AND NULLIF(LTRIM(RTRIM(CodVendedor)), '') IS NOT NULL;

INSERT INTO dbo.SAGCobrosXVendedorMovil (Ano, MES, Vendedor, TotalCobro)
SELECT @YrG, @MoG, LTRIM(RTRIM(CodVendedor)), 52000.00
FROM Movil.dbo.UsuariosMovil
WHERE UPPER(LTRIM(RTRIM(ISNULL(Pais, '')))) LIKE '%GUAT%' AND NULLIF(LTRIM(RTRIM(CodVendedor)), '') IS NOT NULL;
GO

/* ============================================================
   3. DESARROLLOWEB (Vista SAGSaldosFacturasSV en Movil)
   ============================================================ */
USE [DESARROLLOWEB];
GO
IF OBJECT_ID(N'dbo.SAGSaldosFacturas', N'U') IS NOT NULL DROP TABLE dbo.SAGSaldosFacturas;
GO
CREATE TABLE dbo.SAGSaldosFacturas (
    CodigoCliente char(15) NOT NULL,
    NombreCliente char(65) NOT NULL,
    Factura       char(21) NOT NULL,
    FechaVence    datetime NOT NULL,
    Saldo         numeric(19,5) NOT NULL,
    Dias          int NOT NULL,
    Vendedor      char(15) NOT NULL,
    Descripcion   varchar(100) NULL,
    TipoPago      char(21) NOT NULL
);

INSERT INTO dbo.SAGSaldosFacturas (CodigoCliente, NombreCliente, Factura, FechaVence, Saldo, Dias, Vendedor, Descripcion, TipoPago)
SELECT TOP (500)
    CodCliente,
    NomCliente,
    FAC,
    FechaVence,
    Saldo,
    ISNULL(DiasVencido, 0),
    SLPRSNID,
    'Saldo CXC',
    TCredito
FROM Movil.dbo.SAGSaldosCXCMovilSV
WHERE Saldo > 0;
GO
