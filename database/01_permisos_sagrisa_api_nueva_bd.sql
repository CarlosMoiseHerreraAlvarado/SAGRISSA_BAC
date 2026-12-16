/* ============================================================================
   SAGRISA API - Permisos mínimos en SQL Server (0 % DDL) sobre el esquema nuevo
   Compatibilidad con Movil_Respaldo_Ultimo.bak + vistas cross-DB (GPSAG / NUTGT)
   ============================================================================ */

SET NOCOUNT ON;
GO

/* 1. Asegurar usuario [sagrisa_api] en Movil, GPSAG y NUTGT */
USE [Movil];
IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'sagrisa_api')
    CREATE USER [sagrisa_api] FOR LOGIN [sagrisa_api] WITH DEFAULT_SCHEMA = [dbo];
ELSE
    ALTER USER [sagrisa_api] WITH LOGIN = [sagrisa_api];
GRANT CONNECT TO [sagrisa_api];
GO

IF DB_ID(N'GPSAG') IS NOT NULL
BEGIN
    USE [GPSAG];
    IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'sagrisa_api')
        CREATE USER [sagrisa_api] FOR LOGIN [sagrisa_api] WITH DEFAULT_SCHEMA = [dbo];
    ELSE
        ALTER USER [sagrisa_api] WITH LOGIN = [sagrisa_api];
    GRANT CONNECT TO [sagrisa_api];
END
GO

IF DB_ID(N'NUTGT') IS NOT NULL
BEGIN
    USE [NUTGT];
    IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'sagrisa_api')
        CREATE USER [sagrisa_api] FOR LOGIN [sagrisa_api] WITH DEFAULT_SCHEMA = [dbo];
    ELSE
        ALTER USER [sagrisa_api] WITH LOGIN = [sagrisa_api];
    GRANT CONNECT TO [sagrisa_api];
END
GO

/* 2. Permisos en [Movil] */
USE [Movil];
GO

-- Lectura de catálogos, usuarios, clientes, saldos, pedidos y cobros históricos
DECLARE @movilSelect TABLE (Obj sysname);
INSERT INTO @movilSelect (Obj) VALUES
    (N'dbo.UsuariosMovil'),
    (N'dbo.UsuariosMovil_Nueva'),
    (N'dbo.WS_Cliente'),
    (N'dbo.WS_ClienteListPrecio'),
    (N'dbo.WS_ClienteListPrecio_AGRI'),
    (N'dbo.WS_DireccCliente'),
    (N'dbo.ClientesSV'),
    (N'dbo.ClientesGT'),
    (N'dbo.DireccionSV'),
    (N'dbo.DireccionGT'),
    (N'dbo.SAGMovilExistenciasSV'),
    (N'dbo.SAGMovilExistenciasLoteSV'),
    (N'dbo.SAGMovilExistenciasGT'),
    (N'dbo.SAGMovilExistenciasLoteGT'),
    (N'dbo.SAGSaldosCXCMovilSV'),
    (N'dbo.SAGResumenDeudaCliente'),
    (N'dbo.SAGDatosClientesSV'),
    (N'dbo.SAGDatosClientesGT'),
    (N'dbo.SAGDatosClientesWEB'),
    (N'dbo.SAGDetalleFacturasSV'),
    (N'dbo.SAGDetalleFacturasGT'),
    (N'dbo.SAGDetalleVentas'),
    (N'dbo.SAGDetalleVentasGT'),
    (N'dbo.SAGCobros'),
    (N'dbo.SAGCobrosGT'),
    (N'dbo.PedidoEncabezadoH'),
    (N'dbo.PedidoDetalleH'),
    (N'dbo.CalenReportCobrosHistorico'),
    (N'dbo.CalenReportFacturasHistorico'),
    (N'dbo.Banco'),
    (N'dbo.MarcaTarjeta'),
    (N'dbo.TipoPago');

DECLARE @obj sysname, @sql nvarchar(max);
DECLARE cur CURSOR LOCAL FAST_FORWARD FOR SELECT Obj FROM @movilSelect;
OPEN cur;
FETCH NEXT FROM cur INTO @obj;
WHILE @@FETCH_STATUS = 0
BEGIN
    IF OBJECT_ID(@obj, 'U') IS NOT NULL OR OBJECT_ID(@obj, 'V') IS NOT NULL
    BEGIN
        SET @sql = N'GRANT SELECT ON ' + @obj + N' TO [sagrisa_api];';
        EXEC sp_executesql @sql;
    END
    FETCH NEXT FROM cur INTO @obj;
END
CLOSE cur;
DEALLOCATE cur;

-- Lectura y escritura operativa en Pedidos, Correlativos y Cobros
IF OBJECT_ID(N'dbo.Correlativo1', 'U') IS NOT NULL
    GRANT SELECT, UPDATE ON dbo.Correlativo1 TO [sagrisa_api];
IF OBJECT_ID(N'dbo.CorelativosApp', 'U') IS NOT NULL
    GRANT SELECT, INSERT, UPDATE ON dbo.CorelativosApp TO [sagrisa_api];
IF OBJECT_ID(N'dbo.PedidoEncabezado', 'U') IS NOT NULL
    GRANT SELECT, INSERT, UPDATE ON dbo.PedidoEncabezado TO [sagrisa_api];
IF OBJECT_ID(N'dbo.PedidoDetalle', 'U') IS NOT NULL
    GRANT SELECT, INSERT ON dbo.PedidoDetalle TO [sagrisa_api];
IF OBJECT_ID(N'dbo.CalenReportCobros', 'U') IS NOT NULL
    GRANT SELECT, INSERT, UPDATE ON dbo.CalenReportCobros TO [sagrisa_api];
IF OBJECT_ID(N'dbo.CalenReportFacturas', 'U') IS NOT NULL
    GRANT SELECT, INSERT, UPDATE ON dbo.CalenReportFacturas TO [sagrisa_api];
IF OBJECT_ID(N'dbo.CalenlEvidenciaCobrosFactura', 'U') IS NOT NULL
    GRANT SELECT, INSERT ON dbo.CalenlEvidenciaCobrosFactura TO [sagrisa_api];
GO

/* 3. Permisos cross-database en [GPSAG] y [NUTGT] para las vistas de Movil */
IF DB_ID(N'GPSAG') IS NOT NULL
BEGIN
    USE [GPSAG];
    DECLARE @gpsagObjs TABLE (Obj sysname);
    INSERT INTO @gpsagObjs (Obj) VALUES
        (N'dbo.RM00101'), (N'dbo.SY01200'), (N'dbo.IV00101'), (N'dbo.IV00102'), (N'dbo.IV00105'), (N'dbo.IV00300'),
        (N'dbo.SAGPreciosUltimos'), (N'dbo.SAGFacturasHApp'), (N'dbo.SAGDirecciones'),
        (N'dbo.SAGTProyeccionCobrosMeta'), (N'dbo.SAGCobrosXVendedorMovil'),
        (N'dbo.SAGVentasRegionalesConPresupuestos'), (N'dbo.SAGVentasRegionalesConPresupuestosMovil');
    DECLARE @gObj sysname, @gSql nvarchar(max);
    DECLARE gCur CURSOR LOCAL FAST_FORWARD FOR SELECT Obj FROM @gpsagObjs;
    OPEN gCur;
    FETCH NEXT FROM gCur INTO @gObj;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        IF OBJECT_ID(@gObj) IS NOT NULL
        BEGIN
            SET @gSql = N'GRANT SELECT ON ' + @gObj + N' TO [sagrisa_api];';
            EXEC sp_executesql @gSql;
        END
        FETCH NEXT FROM gCur INTO @gObj;
    END
    CLOSE gCur;
    DEALLOCATE gCur;
END
GO

IF DB_ID(N'NUTGT') IS NOT NULL
BEGIN
    USE [NUTGT];
    DECLARE @nutgtObjs TABLE (Obj sysname);
    INSERT INTO @nutgtObjs (Obj) VALUES
        (N'dbo.RM00101'), (N'dbo.SY01200'), (N'dbo.IV00101'), (N'dbo.IV00102'), (N'dbo.IV00105'), (N'dbo.IV00300'),
        (N'dbo.SAGPreciosUltimos'), (N'dbo.SAGFacturasHApp'), (N'dbo.SAGDirecciones'),
        (N'dbo.SAGTProyecCobrosC'), (N'dbo.SAGCobrosXVendedorMovil');
    DECLARE @nObj sysname, @nSql nvarchar(max);
    DECLARE nCur CURSOR LOCAL FAST_FORWARD FOR SELECT Obj FROM @nutgtObjs;
    OPEN nCur;
    FETCH NEXT FROM nCur INTO @nObj;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        IF OBJECT_ID(@nObj) IS NOT NULL
        BEGIN
            SET @nSql = N'GRANT SELECT ON ' + @nObj + N' TO [sagrisa_api];';
            EXEC sp_executesql @nSql;
        END
        FETCH NEXT FROM nCur INTO @nObj;
    END
    CLOSE nCur;
    DEALLOCATE nCur;
END
GO
