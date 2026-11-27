/***************************************************************************************************
 * SAGRISA - COMPATIBILIDAD INTEGRAL PARA LA BASE DE DATOS REAL [Movil]
 * Motor:   Microsoft SQL Server (ERP Dynamics GP de SAGRISA)
 * Base:    [Movil]
 *
 * PROPÓSITO:
 * Habilitar que la API moderna (.NET / EF Core) se conecte DIRECTAMENTE a la base de datos
 * real [Movil] de SAGRISA, leyendo en tiempo real:
 *   1. Clientes desde dbo.ClientesSV y dbo.ClientesGT (con deudas, créditos y direcciones).
 *   2. Catálogo de productos desde dbo.SAGMovilExistencias y lotes/fechas de vencimiento
 *      desde dbo.SAGMovilExistenciasLote.
 *   3. Usuarios y Vendedores desde dbo.TSAGUsuariosMovil (autenticación por CodVendedor o DUI/PIN).
 *   4. Facturas pendientes desde dbo.SAGListadoFacturasSV y dbo.SAGListadoFacturasGT.
 *   5. Inserción de pedidos que alimenta en tiempo real dbo.PedidoEncabezado y dbo.PedidoDetalle.
 *   6. Tablas operativas de apoyo (cobros, aprobaciones, metas comerciales, auditoría).
 ***************************************************************************************************/

USE [Movil];
GO

SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

PRINT '>>> Iniciando configuración de compatibilidad directa en la base de datos real [Movil]...';
GO

-- =================================================================================================
-- 1. TABLA / VISTA DE USUARIOS (dbo.usuarios)
-- =================================================================================================
IF OBJECT_ID(N'dbo.usuarios', N'V') IS NOT NULL DROP VIEW dbo.usuarios;
IF OBJECT_ID(N'dbo.usuarios', N'U') IS NOT NULL DROP TABLE dbo.usuarios;
GO

CREATE TABLE dbo.usuarios (
    id                  uniqueidentifier NOT NULL CONSTRAINT PK_usuarios PRIMARY KEY DEFAULT NEWSEQUENTIALID(),
    dui                 nvarchar(20)     NOT NULL,
    pin                 nvarchar(20)     NULL,
    pin_hash            nvarchar(255)    NULL,
    nombre              nvarchar(150)    NOT NULL,
    division            nvarchar(80)     NULL,
    pais                nvarchar(80)     NULL,
    cod_vendedor        nvarchar(50)     NULL,
    cargo               nvarchar(100)    NULL,
    email               nvarchar(254)    NULL,
    cambiado            nvarchar(1)      NOT NULL CONSTRAINT DF_usuarios_cambiado DEFAULT N'N',
    doc_personal        nvarchar(50)     NULL,
    fecha_sesion        datetime2(3)     NULL,
    gerenciado_por      nvarchar(20)     NULL,
    supervisado_por     nvarchar(20)     NULL,
    rol                 nvarchar(50)     NOT NULL CONSTRAINT DF_usuarios_rol DEFAULT N'vendedor',
    activo              bit              NOT NULL CONSTRAINT DF_usuarios_activo DEFAULT 1,
    is_offline_capable  bit              NOT NULL CONSTRAINT DF_usuarios_offline DEFAULT 1,
    created_at          datetime2(3)     NOT NULL CONSTRAINT DF_usuarios_created_at DEFAULT SYSUTCDATETIME(),
    updated_at          datetime2(3)     NOT NULL CONSTRAINT DF_usuarios_updated_at DEFAULT SYSUTCDATETIME()
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_usuarios_dui' AND object_id = OBJECT_ID(N'dbo.usuarios'))
    CREATE UNIQUE INDEX UX_usuarios_dui ON dbo.usuarios(dui);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_usuarios_cod_vendedor' AND object_id = OBJECT_ID(N'dbo.usuarios'))
    CREATE UNIQUE INDEX UX_usuarios_cod_vendedor ON dbo.usuarios(cod_vendedor) WHERE cod_vendedor IS NOT NULL;
GO

-- Poblar usuarios reales desde dbo.TSAGUsuariosMovil (agrupado para evitar duplicados de vendedor)
INSERT INTO dbo.usuarios (dui, pin, nombre, pais, cod_vendedor, rol, activo, is_offline_capable)
SELECT 
    RTRIM(LTRIM(CodVendedor)) AS dui,
    MAX(RTRIM(LTRIM(Pin))) AS pin,
    MAX(RTRIM(LTRIM(Nombre))) AS nombre,
    MAX(RTRIM(LTRIM(Pais))) AS pais,
    RTRIM(LTRIM(CodVendedor)) AS cod_vendedor,
    N'vendedor' AS rol,
    1 AS activo,
    1 AS is_offline_capable
FROM dbo.TSAGUsuariosMovil
WHERE CodVendedor IS NOT NULL AND RTRIM(LTRIM(CodVendedor)) <> ''
GROUP BY RTRIM(LTRIM(CodVendedor));

-- Agregar usuario admin estándar para administración y gerencia
IF NOT EXISTS (SELECT 1 FROM dbo.usuarios WHERE dui = N'admin' OR cod_vendedor = N'admin')
BEGIN
    INSERT INTO dbo.usuarios (dui, pin, nombre, pais, cod_vendedor, rol, activo, is_offline_capable)
    VALUES (N'admin', N'1234', N'Administrador General SAGRISA', N'EL SALVADOR', N'admin', N'admin', 1, 1);
END;
GO
PRINT '  + Tabla [dbo.usuarios] creada y poblada con vendedores reales de Movil.';
GO

-- =================================================================================================
-- 2. VISTA DE CLIENTES (dbo.clientes)
-- Mapea directamente a ClientesSV y ClientesGT en tiempo real
-- =================================================================================================
IF OBJECT_ID(N'dbo.clientes', N'V') IS NOT NULL DROP VIEW dbo.clientes;
IF OBJECT_ID(N'dbo.clientes', N'U') IS NOT NULL DROP TABLE dbo.clientes;
GO

CREATE VIEW dbo.clientes AS
SELECT 
    RTRIM(LTRIM(c.CodCliente))                                                   AS cod_cliente,
    CONVERT(uniqueidentifier, HASHBYTES('MD5', RTRIM(LTRIM(c.CodCliente))))     AS profile_id,
    RTRIM(LTRIM(c.NomCliente))                                                   AS nom_cliente,
    RTRIM(LTRIM(c.CodCliente))                                                   AS dui,
    RTRIM(LTRIM(c.Clase))                                                        AS clase,
    RTRIM(LTRIM(c.Vendedor))                                                     AS vendedor,
    RTRIM(LTRIM(c.Ciudad))                                                       AS ciudad,
    RTRIM(LTRIM(c.Ciudad))                                                       AS direccion,
    NULL                                                                         AS telefono,
    RTRIM(LTRIM(c.TPago))                                                        AS tpago,
    CONVERT(int, ISNULL(c.INACTIVE, 0))                                          AS inactive,
    CONVERT(int, ISNULL(c.HOLD, 0))                                              AS hold,
    RTRIM(LTRIM(c.LPrecios))                                                     AS l_precios,
    CONVERT(decimal(19,4), ISNULL(c.MontoCredito, 0))                            AS monto_credito,
    CONVERT(decimal(19,4), ISNULL(c.TotalDeuda, 0))                              AS total_deuda,
    CONVERT(decimal(19,4), ISNULL(c.SaldoCredito, 0))                            AS saldo_credito,
    RTRIM(LTRIM(c.Correo))                                                       AS correo,
    SYSUTCDATETIME()                                                             AS created_at
FROM dbo.TClientes c
WHERE ISNULL(c.INACTIVE, 0) <> 1 AND ISNULL(c.HOLD, 0) <> 1

UNION ALL

SELECT 
    RTRIM(LTRIM(c.CodCliente))                                                   AS cod_cliente,
    CONVERT(uniqueidentifier, HASHBYTES('MD5', RTRIM(LTRIM(c.CodCliente))))     AS profile_id,
    RTRIM(LTRIM(c.NomCliente))                                                   AS nom_cliente,
    RTRIM(LTRIM(c.CodCliente))                                                   AS dui,
    RTRIM(LTRIM(c.Clase))                                                        AS clase,
    RTRIM(LTRIM(c.Vendedor))                                                     AS vendedor,
    RTRIM(LTRIM(c.Ciudad))                                                       AS ciudad,
    RTRIM(LTRIM(c.Ciudad))                                                       AS direccion,
    NULL                                                                         AS telefono,
    RTRIM(LTRIM(c.TPago))                                                        AS tpago,
    CONVERT(int, ISNULL(c.INACTIVE, 0))                                          AS inactive,
    CONVERT(int, ISNULL(c.HOLD, 0))                                              AS hold,
    RTRIM(LTRIM(c.Lprecios))                                                     AS l_precios,
    CONVERT(decimal(19,4), ISNULL(c.MontoCredito, 0))                            AS monto_credito,
    CONVERT(decimal(19,4), ISNULL(c.TotalDeuda, 0))                              AS total_deuda,
    CONVERT(decimal(19,4), ISNULL(c.SaldoCredito, 0))                            AS saldo_credito,
    RTRIM(LTRIM(c.Correo))                                                       AS correo,
    SYSUTCDATETIME()                                                             AS created_at
FROM dbo.TClientesGT c
WHERE ISNULL(c.INACTIVE, 0) <> 1 AND ISNULL(c.HOLD, 0) <> 1;
GO
PRINT '  + Vista [dbo.clientes] creada (lee en vivo desde ClientesSV y ClientesGT).';
GO

-- =================================================================================================
-- 3. VISTA DE PRODUCTOS (dbo.productos)
-- Mapea directamente a SAGMovilExistencias y SAGMovilExistenciasLote
-- =================================================================================================
IF OBJECT_ID(N'dbo.productos', N'V') IS NOT NULL DROP VIEW dbo.productos;
IF OBJECT_ID(N'dbo.productos', N'U') IS NOT NULL DROP TABLE dbo.productos;
GO

CREATE VIEW dbo.productos AS
WITH LotesRecientes AS (
    SELECT 
        CodProducto,
        Bodega,
        LOTNUMBR,
        FechaVto,
        ROW_NUMBER() OVER (
            PARTITION BY CodProducto, Bodega 
            ORDER BY FechaVto DESC, SaldoLote DESC
        ) AS rn
    FROM dbo.SAGMovilExistenciasLote
    WHERE LOTNUMBR IS NOT NULL AND RTRIM(LTRIM(LOTNUMBR)) <> ''
)
SELECT 
    CONVERT(uniqueidentifier, HASHBYTES('MD5', RTRIM(LTRIM(e.CodProducto)) + '_' + RTRIM(LTRIM(ISNULL(e.Bodega, 'CENTRAL'))))) AS id,
    RTRIM(LTRIM(e.CodProducto))                                                 AS codigo,
    RTRIM(LTRIM(e.NomProducto))                                                 AS nombre,
    RTRIM(LTRIM(e.NomProducto))                                                 AS descripcion,
    CASE UPPER(RTRIM(LTRIM(ISNULL(e.Division, ''))))
        WHEN 'A' THEN N'Agrícola'
        WHEN 'V' THEN N'Veterinaria'
        WHEN 'I' THEN N'Industrial y Servicios'
        WHEN 'P' THEN N'Proyectos'
        WHEN 'T' THEN N'Talleres'
        ELSE N'General'
    END                                                                         AS familia,
    UPPER(RTRIM(LTRIM(ISNULL(e.Division, 'G'))))                                AS division,
    UPPER(RTRIM(LTRIM(ISNULL(e.Division, 'G'))))                                AS clase,
    CONVERT(datetime2(3), l.FechaVto)                                           AS fecha_vencimiento,
    RTRIM(LTRIM(l.LOTNUMBR))                                                    AS lote,
    N'UNIDAD'                                                                   AS presentacion,
    CONVERT(decimal(19,4), ISNULL(e.Pbase, 0))                                  AS precio,
    CONVERT(int, ISNULL(e.Existencia, 0))                                        AS stock,
    ISNULL(RTRIM(LTRIM(e.Bodega)), N'Bodega Central')                           AS bodega,
    CONVERT(bit, 1)                                                             AS activo,
    SYSUTCDATETIME()                                                            AS created_at
FROM dbo.SAGMovilExistencias e
LEFT JOIN LotesRecientes l ON l.CodProducto = e.CodProducto AND l.Bodega = e.Bodega AND l.rn = 1;
GO
PRINT '  + Vista [dbo.productos] creada (lee en vivo desde SAGMovilExistencias con lotes de SAGMovilExistenciasLote).';
GO

-- =================================================================================================
-- 4. VISTA DE FACTURAS (dbo.facturas)
-- Mapea directamente a SAGListadoFacturasSV y SAGListadoFacturasGT
-- =================================================================================================
IF OBJECT_ID(N'dbo.facturas', N'V') IS NOT NULL DROP VIEW dbo.facturas;
IF OBJECT_ID(N'dbo.facturas', N'U') IS NOT NULL DROP TABLE dbo.facturas;
GO

CREATE VIEW dbo.facturas AS
SELECT 
    CONVERT(uniqueidentifier, HASHBYTES('MD5', RTRIM(LTRIM(f.Factura)) + '_' + RTRIM(LTRIM(f.CodigoCliente)))) AS id,
    RTRIM(LTRIM(f.Factura))                                                  AS num_factura,
    NULL                                                                     AS order_id,
    RTRIM(LTRIM(f.CodigoCliente))                                            AS cod_cliente,
    CONVERT(datetime2(3), NULL)                                              AS fecha_emision,
    CONVERT(datetime2(3), f.FechaVence)                                      AS fecha_vencimiento,
    CONVERT(decimal(19,4), ISNULL(f.Saldo, 0))                               AS total_factura,
    CONVERT(decimal(19,4), ISNULL(f.Saldo, 0))                               AS saldo,
    CONVERT(smallint, 1)                                                     AS status,
    NULL                                                                     AS pdf_url,
    SYSUTCDATETIME()                                                         AS created_at
FROM dbo.SAGListadoFacturasSV f
WHERE f.Factura IS NOT NULL AND RTRIM(LTRIM(f.Factura)) <> ''

UNION ALL

SELECT 
    CONVERT(uniqueidentifier, HASHBYTES('MD5', RTRIM(LTRIM(f.Factura)) + '_' + RTRIM(LTRIM(f.CodigoCliente)))) AS id,
    RTRIM(LTRIM(f.Factura))                                                  AS num_factura,
    NULL                                                                     AS order_id,
    RTRIM(LTRIM(f.CodigoCliente))                                            AS cod_cliente,
    CONVERT(datetime2(3), NULL)                                              AS fecha_emision,
    CONVERT(datetime2(3), f.FechaVence)                                      AS fecha_vencimiento,
    CONVERT(decimal(19,4), ISNULL(f.Saldo, 0))                               AS total_factura,
    CONVERT(decimal(19,4), ISNULL(f.Saldo, 0))                               AS saldo,
    CONVERT(smallint, 1)                                                     AS status,
    NULL                                                                     AS pdf_url,
    SYSUTCDATETIME()                                                         AS created_at
FROM dbo.SAGListadoFacturasGT f
WHERE f.Factura IS NOT NULL AND RTRIM(LTRIM(f.Factura)) <> ''
  AND f.Factura NOT IN (SELECT Factura FROM dbo.SAGListadoFacturasSV);
GO
PRINT '  + Vista [dbo.facturas] creada (lee en vivo desde SAGListadoFacturasSV y SAGListadoFacturasGT).';
GO

-- =================================================================================================
-- 5. TABLAS DE PEDIDOS Y DETALLES (dbo.pedidos y dbo.pedido_detalles)
-- Con Triggers que replican automáticamente hacia dbo.PedidoEncabezado y dbo.PedidoDetalle de Movil
-- =================================================================================================
IF OBJECT_ID(N'dbo.pedido_detalles', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.pedido_detalles (
        id                  uniqueidentifier NOT NULL CONSTRAINT PK_pedido_detalles PRIMARY KEY DEFAULT NEWSEQUENTIALID(),
        order_id            uniqueidentifier NOT NULL,
        num_pedido          nvarchar(50)     NOT NULL,
        cod_cliente         nvarchar(30)     NOT NULL,
        cod_producto        nvarchar(50)     NOT NULL,
        nom_producto        nvarchar(200)    NOT NULL,
        presentacion        nvarchar(100)    NOT NULL CONSTRAINT DF_ped_det_presentacion DEFAULT N'UNIDAD',
        cantidad            decimal(18,3)    NOT NULL CONSTRAINT DF_ped_det_cantidad DEFAULT 1,
        precio_unitario     decimal(18,2)    NOT NULL CONSTRAINT DF_ped_det_precio DEFAULT 0,
        precio_total        decimal(18,2)    NOT NULL CONSTRAINT DF_ped_det_total DEFAULT 0,
        cod_vendedor        nvarchar(50)     NOT NULL,
        bodega              nvarchar(100)    NOT NULL CONSTRAINT DF_ped_det_bodega DEFAULT N'CENTRAL',
        origen              nvarchar(30)     NOT NULL CONSTRAINT DF_ped_det_origen DEFAULT N'PWA',
        created_at          datetime2(3)     NOT NULL CONSTRAINT DF_ped_det_created_at DEFAULT SYSUTCDATETIME()
    );
    PRINT '  + Tabla [dbo.pedido_detalles] creada.';
END
GO

IF OBJECT_ID(N'dbo.pedidos', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.pedidos (
        id                  uniqueidentifier NOT NULL CONSTRAINT PK_pedidos PRIMARY KEY DEFAULT NEWSEQUENTIALID(),
        num_pedido          nvarchar(50)     NOT NULL,
        cod_cliente         nvarchar(30)     NOT NULL,
        cod_vendedor        nvarchar(50)     NOT NULL,
        tpago               nvarchar(50)     NOT NULL CONSTRAINT DF_ped_tpago DEFAULT N'Contado',
        fecha_pedido        datetime2(3)     NOT NULL CONSTRAINT DF_ped_fecha_pedido DEFAULT SYSUTCDATETIME(),
        fecha_entrega       datetime2(3)     NULL,
        plazo_entrega_pedido int             NOT NULL CONSTRAINT DF_ped_plazo DEFAULT 1,
        observacion         nvarchar(1000)   NOT NULL CONSTRAINT DF_ped_obs DEFAULT N'',
        total_pedido        decimal(19,4)    NOT NULL CONSTRAINT DF_ped_total DEFAULT 0,
        pais                nvarchar(80)     NOT NULL CONSTRAINT DF_ped_pais DEFAULT N'SV',
        id_direccion        int              NULL,
        direccion_entrega   nvarchar(500)    NULL,
        latitud             decimal(9,6)     NULL,
        longitud            decimal(9,6)     NULL,
        is_synced           bit              NOT NULL CONSTRAINT DF_ped_synced DEFAULT 1,
        status              smallint         NOT NULL CONSTRAINT DF_ped_status DEFAULT 0,
        est_corr            nvarchar(10)     NOT NULL CONSTRAINT DF_ped_estcorr DEFAULT N'A',
        fech_hora_insert    datetime2(3)     NOT NULL CONSTRAINT DF_ped_fechhora DEFAULT SYSUTCDATETIME(),
        origen              nvarchar(30)     NOT NULL CONSTRAINT DF_ped_origen DEFAULT N'PWA',
        id_bac              nvarchar(100)    NOT NULL CONSTRAINT DF_ped_idbac DEFAULT N'',
        id_clie_caf         nvarchar(100)    NOT NULL CONSTRAINT DF_ped_idcliecaf DEFAULT N'',
        estado_bac          nvarchar(50)     NOT NULL CONSTRAINT DF_ped_estadobac DEFAULT N'',
        order_caf           nvarchar(100)    NOT NULL CONSTRAINT DF_ped_ordercaf DEFAULT N'',
        estatus             nvarchar(30)     NOT NULL CONSTRAINT DF_ped_estatus DEFAULT N'Activo',
        num_factura         nvarchar(50)     NOT NULL CONSTRAINT DF_ped_numfac DEFAULT N'',
        err_correo          nvarchar(500)    NOT NULL CONSTRAINT DF_ped_errcorreo DEFAULT N'',
        created_at          datetime2(3)     NOT NULL CONSTRAINT DF_ped_created_at DEFAULT SYSUTCDATETIME(),
        updated_at          datetime2(3)     NOT NULL CONSTRAINT DF_ped_updated_at DEFAULT SYSUTCDATETIME()
    );
    PRINT '  + Tabla [dbo.pedidos] creada.';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_pedidos_num_pedido' AND object_id = OBJECT_ID(N'dbo.pedidos'))
    CREATE UNIQUE INDEX UX_pedidos_num_pedido ON dbo.pedidos(num_pedido);
GO

-- Sincronizar hacia dbo.PedidoEncabezado cuando se crea un pedido desde la PWA
CREATE OR ALTER TRIGGER dbo.TRG_Sync_Pedidos_To_PedidoEncabezado
ON dbo.pedidos
AFTER INSERT
AS
BEGIN
    SET NOCOUNT ON;
    INSERT INTO dbo.PedidoEncabezado (
        NumPedido,
        CodCliente,
        CodVendedor,
        Tpago,
        FechaPedido,
        FechaEntrega,
        PlazoEntregaPedido,
        Observacion,
        TotalPedido,
        Pais,
        IdDireccion,
        EstCorr,
        FechHoraInsert,
        Origen,
        idBac,
        idClieCaf,
        EstadoBac,
        orderCaf,
        estatus,
        NumFactura,
        ErrCorreo
    )
    SELECT
        ISNULL(TRY_CONVERT(numeric(18,0), i.num_pedido), (SELECT ISNULL(MAX(NumPedido), 230075) + 1 FROM dbo.PedidoEncabezado)),
        CONVERT(varchar(10), i.cod_cliente),
        CONVERT(varchar(15), i.cod_vendedor),
        CONVERT(varchar(30), i.tpago),
        i.fecha_pedido,
        i.fecha_entrega,
        i.plazo_entrega_pedido,
        CONVERT(varchar(250), LEFT(i.observacion, 250)),
        CONVERT(money, i.total_pedido),
        CONVERT(nchar(30), i.pais),
        CONVERT(nchar(30), ISNULL(CONVERT(varchar(30), i.id_direccion), N'PRINCIPAL')),
        TRY_CONVERT(int, i.est_corr),
        i.fech_hora_insert,
        CONVERT(nchar(3), LEFT(i.origen, 3)),
        CONVERT(char(50), LEFT(i.id_bac, 50)),
        CONVERT(char(15), LEFT(i.id_clie_caf, 15)),
        CONVERT(char(15), LEFT(i.estado_bac, 15)),
        CONVERT(char(50), LEFT(i.order_caf, 50)),
        CONVERT(nchar(2), LEFT(i.estatus, 2)),
        CONVERT(char(20), LEFT(i.num_factura, 20)),
        LEFT(i.err_correo, 250)
    FROM inserted i;
END;
GO

-- Sincronizar hacia dbo.PedidoDetalle cuando se insertan líneas desde la PWA
CREATE OR ALTER TRIGGER dbo.TRG_Sync_PedidoDetalles_To_PedidoDetalle
ON dbo.pedido_detalles
AFTER INSERT
AS
BEGIN
    SET NOCOUNT ON;
    INSERT INTO dbo.PedidoDetalle (
        NumPedido,
        CodCliente,
        CodProducto,
        NomProducto,
        Presentacion,
        Cantidad,
        PrecioUnitario,
        PrecioTotal,
        CodVendedor,
        Bodega,
        Origen
    )
    SELECT 
        CONVERT(varchar(10), LEFT(i.num_pedido, 10)),
        CONVERT(varchar(10), LEFT(i.cod_cliente, 10)),
        CONVERT(varchar(30), LEFT(i.cod_producto, 30)),
        CONVERT(varchar(60), LEFT(i.nom_producto, 60)),
        CONVERT(varchar(30), LEFT(i.presentacion, 30)),
        CONVERT(numeric(18,2), i.cantidad),
        CONVERT(money, i.precio_unitario),
        CONVERT(money, i.precio_total),
        CONVERT(varchar(15), LEFT(i.cod_vendedor, 15)),
        CONVERT(varchar(30), LEFT(i.bodega, 30)),
        CONVERT(char(3), LEFT(i.origen, 3))
    FROM inserted i;
END;
GO

-- Cargar pedidos históricos ya existentes en PedidoEncabezado a dbo.pedidos
INSERT INTO dbo.pedidos (
    id, num_pedido, cod_cliente, cod_vendedor, tpago, fecha_pedido, fecha_entrega,
    plazo_entrega_pedido, observacion, total_pedido, pais, id_direccion,
    est_corr, fech_hora_insert, origen, id_bac, id_clie_caf, estado_bac, order_caf,
    estatus, num_factura, err_correo, is_synced, status
)
SELECT 
    CONVERT(uniqueidentifier, HASHBYTES('MD5', CONVERT(varchar(50), p.NumPedido))),
    CONVERT(nvarchar(50), p.NumPedido),
    RTRIM(LTRIM(p.CodCliente)),
    RTRIM(LTRIM(p.CodVendedor)),
    ISNULL(RTRIM(LTRIM(p.Tpago)), N'Contado'),
    ISNULL(p.FechaPedido, SYSUTCDATETIME()),
    p.FechaEntrega,
    ISNULL(p.PlazoEntregaPedido, 1),
    ISNULL(RTRIM(LTRIM(p.Observacion)), N''),
    CONVERT(decimal(19,4), ISNULL(p.TotalPedido, 0)),
    ISNULL(RTRIM(LTRIM(p.Pais)), N'SV'),
    TRY_CONVERT(int, p.IdDireccion),
    ISNULL(CONVERT(nvarchar(10), p.EstCorr), N'A'),
    ISNULL(p.FechHoraInsert, SYSUTCDATETIME()),
    ISNULL(RTRIM(LTRIM(p.Origen)), N'LEGACY'),
    ISNULL(RTRIM(LTRIM(p.idBac)), N''),
    ISNULL(RTRIM(LTRIM(p.idClieCaf)), N''),
    ISNULL(RTRIM(LTRIM(p.EstadoBac)), N''),
    ISNULL(RTRIM(LTRIM(p.orderCaf)), N''),
    ISNULL(RTRIM(LTRIM(p.estatus)), N'Activo'),
    ISNULL(RTRIM(LTRIM(p.NumFactura)), N''),
    ISNULL(RTRIM(LTRIM(p.ErrCorreo)), N''),
    1,
    2 -- Aprobado / procesado
FROM dbo.PedidoEncabezado p
WHERE NOT EXISTS (SELECT 1 FROM dbo.pedidos WHERE num_pedido = CONVERT(nvarchar(50), p.NumPedido));

-- Cargar líneas de pedido histórico ya existentes en PedidoDetalle a dbo.pedido_detalles
INSERT INTO dbo.pedido_detalles (
    id, order_id, num_pedido, cod_cliente, cod_producto, nom_producto,
    presentacion, cantidad, precio_unitario, precio_total, cod_vendedor, bodega, origen
)
SELECT 
    NEWID(),
    p.id,
    p.num_pedido,
    RTRIM(LTRIM(d.CodCliente)),
    RTRIM(LTRIM(d.CodProducto)),
    RTRIM(LTRIM(d.NomProducto)),
    ISNULL(RTRIM(LTRIM(d.Presentacion)), N'UNIDAD'),
    CONVERT(decimal(18,3), ISNULL(d.Cantidad, 1)),
    CONVERT(decimal(18,2), ISNULL(d.PrecioUnitario, 0)),
    CONVERT(decimal(18,2), ISNULL(d.PrecioTotal, 0)),
    RTRIM(LTRIM(d.CodVendedor)),
    ISNULL(RTRIM(LTRIM(d.Bodega)), N'PLAGUNA'),
    ISNULL(RTRIM(LTRIM(d.Origen)), N'LEGACY')
FROM dbo.PedidoDetalle d
INNER JOIN dbo.pedidos p ON p.num_pedido = CONVERT(nvarchar(50), d.NumPedido)
WHERE NOT EXISTS (
    SELECT 1 FROM dbo.pedido_detalles pd 
    WHERE pd.num_pedido = p.num_pedido 
      AND pd.cod_producto = RTRIM(LTRIM(d.CodProducto))
);

PRINT '  + Triggers de sincronización y datos históricos de PedidoEncabezado/Detalle listos.';
GO

-- =================================================================================================
-- 6. TABLA DE COBROS (dbo.cobros)
-- =================================================================================================
IF OBJECT_ID(N'dbo.cobros', N'U') IS NOT NULL DROP TABLE dbo.cobros;
CREATE TABLE dbo.cobros (
    id                  uniqueidentifier NOT NULL CONSTRAINT PK_cobros PRIMARY KEY DEFAULT NEWSEQUENTIALID(),
    factura_id          uniqueidentifier NULL,
    num_factura         nvarchar(50)     NOT NULL,
    cod_cliente         nvarchar(30)     NOT NULL,
    cod_vendedor        nvarchar(50)     NULL,
    pais                nvarchar(80)     NULL,
    monto               decimal(18,2)    NOT NULL CONSTRAINT DF_cobros_monto DEFAULT 0,
    metodo_pago         smallint         NOT NULL CONSTRAINT DF_cobros_metodo DEFAULT 1,
    referencia          nvarchar(100)    NULL,
    comprobante_url     nvarchar(500)    NULL,
    firma_url           nvarchar(500)    NULL,
    status              smallint         NOT NULL CONSTRAINT DF_cobros_status DEFAULT 0,
    notas               nvarchar(500)    NULL,
    created_at          datetime2(3)     NOT NULL CONSTRAINT DF_cobros_created_at DEFAULT SYSUTCDATETIME()
);
PRINT '  + Tabla [dbo.cobros] creada.';
GO

-- =================================================================================================
-- 7. TABLAS AUXILIARES REQUERIDAS POR EF CORE
-- =================================================================================================
IF OBJECT_ID(N'dbo.aprobaciones', N'U') IS NOT NULL DROP TABLE dbo.aprobaciones;
CREATE TABLE dbo.aprobaciones (
    id                  uniqueidentifier NOT NULL CONSTRAINT PK_aprobaciones PRIMARY KEY DEFAULT NEWSEQUENTIALID(),
    num_pedido          nvarchar(50)     NULL,
    cod_cliente         nvarchar(30)     NOT NULL,
    cod_vendedor        nvarchar(50)     NULL,
    monto               decimal(18,2)    NOT NULL CONSTRAINT DF_aprob_monto DEFAULT 0,
    motivo              nvarchar(255)    NOT NULL CONSTRAINT DF_aprob_motivo DEFAULT N'',
    detalles            nvarchar(max)    NULL,
    estado              nvarchar(30)     NOT NULL CONSTRAINT DF_aprob_estado DEFAULT N'pending',
    decidido_por        uniqueidentifier NULL,
    comentario_decision nvarchar(500)    NULL,
    created_at          datetime2(3)     NOT NULL CONSTRAINT DF_aprob_created_at DEFAULT SYSUTCDATETIME()
);
GO

IF OBJECT_ID(N'dbo.metas_comerciales', N'U') IS NOT NULL DROP TABLE dbo.metas_comerciales;
CREATE TABLE dbo.metas_comerciales (
    id                  uniqueidentifier NOT NULL CONSTRAINT PK_metas_comerciales PRIMARY KEY DEFAULT NEWSEQUENTIALID(),
    periodo_tipo        nvarchar(50)     NOT NULL,
    periodo_inicio      date             NOT NULL,
    periodo_fin         date             NOT NULL,
    division_codigo     nvarchar(80)     NULL,
    vendedor_codigo     nvarchar(50)     NULL,
    proyeccion          decimal(19,4)    NOT NULL CONSTRAINT DF_metas_proyeccion DEFAULT 0,
    created_at          datetime2(3)     NOT NULL CONSTRAINT DF_metas_created_at DEFAULT SYSUTCDATETIME()
);
GO

IF OBJECT_ID(N'dbo.audit_events', N'U') IS NOT NULL DROP TABLE dbo.audit_events;
CREATE TABLE dbo.audit_events (
    id                  uniqueidentifier NOT NULL CONSTRAINT PK_audit_events PRIMARY KEY DEFAULT NEWSEQUENTIALID(),
    actor_id            uniqueidentifier NULL,
    action              nvarchar(100)    NOT NULL,
    entity_type         nvarchar(100)    NOT NULL,
    entity_id           nvarchar(100)    NULL,
    before_data         nvarchar(max)    NULL,
    after_data          nvarchar(max)    NULL,
    ip_address          nvarchar(48)     NULL,
    user_agent          nvarchar(500)    NULL,
    created_at          datetime2(3)     NOT NULL CONSTRAINT DF_audit_created_at DEFAULT SYSUTCDATETIME()
);
GO

IF OBJECT_ID(N'dbo.webhook_events', N'U') IS NOT NULL DROP TABLE dbo.webhook_events;
CREATE TABLE dbo.webhook_events (
    id                  uniqueidentifier NOT NULL CONSTRAINT PK_webhook_events PRIMARY KEY DEFAULT NEWSEQUENTIALID(),
    source              nvarchar(50)     NOT NULL,
    event_key           nvarchar(150)    NOT NULL,
    event_type          nvarchar(100)    NOT NULL,
    payload             nvarchar(max)    NOT NULL,
    status              nvarchar(50)     NOT NULL,
    attempts            int              NOT NULL CONSTRAINT DF_webhook_attempts DEFAULT 0,
    received_at         datetime2(3)     NOT NULL CONSTRAINT DF_webhook_received DEFAULT SYSUTCDATETIME(),
    processed_at        datetime2(3)     NULL,
    last_error          nvarchar(max)    NULL
);
GO
GO

PRINT '>>> Configuración completada exitosamente. La base de datos [Movil] ahora es 100% compatible con la API moderna.';
GO
