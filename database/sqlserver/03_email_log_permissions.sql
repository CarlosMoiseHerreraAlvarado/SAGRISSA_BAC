-- Ejecutar por un DBA en la base Movil tras validar el principal de API.
-- Este script solo concede permisos; no cambia el esquema y no se ejecuta durante las pruebas.
GRANT SELECT, INSERT, UPDATE ON OBJECT::dbo.BitacoraCorreosEnviadosCobros TO [sagrisa_api];
GRANT SELECT, UPDATE ON OBJECT::dbo.CorreosPendientes TO [sagrisa_api];
GRANT INSERT ON OBJECT::dbo.BitacoraCorreosEnviados TO [sagrisa_api];
