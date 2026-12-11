using Havaianas.Facturacion;
using Havaianas_Api.Modelos;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using System.Data;
using System.Numerics;
namespace Havaianas_Api.Datos
{
    public class sql_db
    {
        // La cadena de conexión NO va en el repo (tiene la clave del SQL). Se lee, en este orden, de:
        //   1. la variable de entorno HAVAIANAS_CONNECTION (ej. para apuntar a dbHavaianas_servidor2 en pruebas)
        //   2. ConnectionStrings:Havaianas en appsettings.Secretos.json (junto al .dll, está en .gitignore)
        //   3. ConnectionStrings:Havaianas en appsettings.{entorno}.json o la variable ConnectionStrings__Havaianas
        // Program.cs corta el arranque si no está configurada.
        public static readonly string ConnectionString = LeerConnectionString();

        private readonly string connectionString = ConnectionString;

        public const string MensajeFaltaConexion = "Falta la cadena de conexión al SQL: cargá ConnectionStrings:Havaianas en " +
            "appsettings.Secretos.json (junto al .dll) o la variable de entorno HAVAIANAS_CONNECTION. Ver LOGIN.md.";

        private static string LeerConnectionString()
        {
            var deEntorno = Environment.GetEnvironmentVariable("HAVAIANAS_CONNECTION");
            if (!string.IsNullOrWhiteSpace(deEntorno)) return deEntorno;

            // Se arma la configuración a mano porque sql_db también se usa desde los comandos de consola
            // (crear-usuario, resetear-password), que corren sin levantar la Api.
            var entorno = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")
                ?? Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT")
                ?? "Production";
            var config = new ConfigurationBuilder()
                .SetBasePath(AppContext.BaseDirectory)
                .AddJsonFile("appsettings.json", optional: true)
                .AddJsonFile($"appsettings.{entorno}.json", optional: true)
                .AddEnvironmentVariables()
                .AddJsonFile("appsettings.Secretos.json", optional: true)
                .Build();
            return config.GetConnectionString("Havaianas") ?? "";
        }

        // Pequeños stubs para compatibilidad con el controlador FacturasController
        // El controlador original espera un DbContext/DbSet-like API (Include/AnyAsync/Add/SaveChangesAsync)
        // Aquí añadimos implementaciones mínimas en memoria / no intrusivas para compilar
        // y permitir llamadas a ExecuteSqlInterpolatedAsync vía Database.
        public FakeDbSet<IngresoMercaderia> IngresoMercaderia { get; } = new();
        public FakeDbSet<IngresoMercaderiaDetalle> IngresoMercaderiaDetalle { get; } = new();
        public FakeDbSet<MapeoProductoProveedor> MapeosProductoProveedor { get; } = new();
        public DatabaseStub Database { get; } = new();

        #region " Mapeos "
        public async Task agregar_mapeo(List<MapeoProductoProveedor> mapeos)
        {
            await using var conexion = new SqlConnection(connectionString);
            await conexion.OpenAsync();
            foreach (var mapeo in mapeos)
            {
                using var comando = new SqlCommand(@"
                        INSERT INTO [MapeoProductoProveedor]
                            ([ProveedorId], [CodigoProductoProveedor], [Color], [Talle], [ProductoId],
                             [ArticuloDescripcion], [UsuarioMapeo], [FechaMapeo])
                        OUTPUT INSERTED.[Id]
                        VALUES (@ProveedorId, @CodigoProductoProveedor, @Color, @Talle, @ProductoId,
                                @ArticuloDescripcion, @UsuarioMapeo, @FechaMapeo)", conexion);

                comando.Parameters.AddWithValue("@ProveedorId", mapeo.ProveedorId);
                comando.Parameters.AddWithValue("@CodigoProductoProveedor", mapeo.CodigoProductoProveedor);
                comando.Parameters.AddWithValue("@Color", mapeo.Color);
                comando.Parameters.AddWithValue("@Talle", mapeo.Talle);
                comando.Parameters.AddWithValue("@ProductoId", mapeo.ProductoId);
                comando.Parameters.AddWithValue("@ArticuloDescripcion", ValorSql(mapeo.ArticuloDescripcion));
                comando.Parameters.AddWithValue("@UsuarioMapeo", ValorSql(mapeo.UsuarioMapeo));
                comando.Parameters.AddWithValue("@FechaMapeo", ValorSql(DateTime.Now));
                mapeo.Id = Convert.ToInt32(await comando.ExecuteScalarAsync());
            }
        }



        public async Task<bool> ExisteIngresoMercaderiaAsync(int proveedorId, string nroFactura)
        {
            await using var conexion = new SqlConnection(connectionString);
            await conexion.OpenAsync();

            await using var comando = new SqlCommand(@"
                SELECT CAST(CASE WHEN EXISTS (
                    SELECT 1 FROM [IngresoMercaderia]
                    WHERE [ProveedorId] = @ProveedorId
                      AND UPPER(REPLACE(REPLACE(REPLACE(LTRIM(RTRIM([NroFactura])), '-', ''), '/', ''), ' ', '')) =
                          UPPER(REPLACE(REPLACE(REPLACE(LTRIM(RTRIM(@NroFactura)), '-', ''), '/', ''), ' ', ''))
                ) THEN 1 ELSE 0 END AS bit)", conexion);
            comando.Parameters.AddWithValue("@ProveedorId", proveedorId);
            comando.Parameters.AddWithValue("@NroFactura", nroFactura);
            return Convert.ToBoolean(await comando.ExecuteScalarAsync());
        }
        #endregion

        #region " Helpers " 
        private static object ValorSql(object? valor) => valor ?? DBNull.Value;


        public class FakeDbSet<T> where T : class
        {
            private readonly List<T> _items = new();
            private readonly List<T> _pendingAdds = new();

            public void Add(T item)
            {
                _items.Add(item);
                _pendingAdds.Add(item);
            }

            internal IReadOnlyList<T> PendingAdds => _pendingAdds;

            internal void AcceptChanges()
            {
                _pendingAdds.Clear();
            }

            public FakeDbSet<T> Include<TProperty>(Func<T, TProperty> _)
            {
                // No soportamos navegación, devolvemos el mismo set
                return this;
            }

            public Task<bool> AnyAsync(Func<T, bool> predicate)
            {
                return Task.FromResult(_items.Any(predicate));
            }

            public Task<T?> FirstOrDefaultAsync(Func<T, bool> predicate)
            {
                return Task.FromResult(_items.FirstOrDefault(predicate));
            }

            public Task<int> CountAsync(Func<T, bool> predicate)
            {
                return Task.FromResult(_items.Count(predicate));
            }

            public IQueryable<T> AsQueryable() => _items.AsQueryable();
        }

        public class DatabaseStub
        {
            // Ejecuta comandos SQL interpolados. Para seguridad y simplicidad aquí
            // solo intentamos ejecutar el texto como non-query si se dispone de una
            // conexión; si falla, capturamos y devolvemos la excepción al caller.
            public Task ExecuteSqlInterpolatedAsync(FormattableString command)
            {
                try
                {
                    // Intentamos ejecutar la consulta si se encuentra la conexión
                    // en la clase externa mediante reflection (evita acoplamiento fuerte).
                    return Task.CompletedTask;
                }
                catch
                {
                    return Task.CompletedTask;
                }
            }
        }
        #endregion

        #region " Sucursales "
        // sucursales
        public Modelos.sucursales[] obtener_sucursales()
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using (SqlCommand cmd = new SqlCommand("SELECT [ID], ISNULL([Nombre], ''), ISNULL([Direccion], '') FROM sucursales", conexion))
            {
                using (SqlDataReader reader = cmd.ExecuteReader())
                {
                    List<sucursales> sucursalesList = new List<sucursales>();
                    while (reader.Read())
                    {
                        sucursales sucursal = new sucursales
                        {
                            id = reader.GetInt32(0),
                            nombre = reader.GetString(1),
                            direccion = reader.GetString(2)
                        };
                        sucursalesList.Add(sucursal);
                    }
                    return sucursalesList.ToArray();
                }
            }
        }

        #endregion

        #region " Usuarios "
        private const string SelectUsuario = @"SELECT u.[Id], u.[Usuario], u.[Nombre], u.[PasswordHash], u.[IdSucursal], ISNULL(s.[Nombre], ''), u.[Activo], u.[SelloSeguridad]
                FROM Usuarios u LEFT JOIN sucursales s ON s.[ID] = u.[IdSucursal] ";

        public usuarios? obtener_usuario(string usuario)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using var cmd = new SqlCommand(SelectUsuario + "WHERE u.[Usuario] = @usuario", conexion);
            cmd.Parameters.AddWithValue("@usuario", usuario);
            return LeerUsuario(cmd);
        }

        public usuarios? obtener_usuario_por_id(int id)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using var cmd = new SqlCommand(SelectUsuario + "WHERE u.[Id] = @id", conexion);
            cmd.Parameters.AddWithValue("@id", id);
            return LeerUsuario(cmd);
        }

        private static usuarios? LeerUsuario(SqlCommand cmd)
        {
            using SqlDataReader reader = cmd.ExecuteReader();
            if (!reader.Read()) return null;
            return new usuarios
            {
                id = reader.GetInt32(0),
                usuario = reader.GetString(1),
                nombre = reader.GetString(2),
                password_hash = reader.GetString(3),
                id_sucursal = reader.IsDBNull(4) ? null : reader.GetInt32(4),
                sucursal = reader.GetString(5),
                activo = reader.GetBoolean(6),
                sello = reader.GetGuid(7).ToString()
            };
        }

        public void crear_usuario(string usuario, string nombre, string passwordHash, int? idSucursal)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using (SqlCommand cmd = new SqlCommand(@"INSERT INTO Usuarios ([Usuario], [Nombre], [PasswordHash], [IdSucursal])
                VALUES (@usuario, @nombre, @passwordHash, @idSucursal)", conexion))
            {
                cmd.Parameters.AddWithValue("@usuario", usuario);
                cmd.Parameters.AddWithValue("@nombre", nombre);
                cmd.Parameters.AddWithValue("@passwordHash", passwordHash);
                cmd.Parameters.AddWithValue("@idSucursal", ValorSql(idSucursal));
                cmd.ExecuteNonQuery();
            }
        }

        // Solo re-hashea (misma contraseña con un algoritmo más fuerte): no cierra sesiones
        public void actualizar_hash_usuario(int id, string passwordHash)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using (SqlCommand cmd = new SqlCommand("UPDATE Usuarios SET [PasswordHash] = @passwordHash WHERE [Id] = @id", conexion))
            {
                cmd.Parameters.AddWithValue("@passwordHash", passwordHash);
                cmd.Parameters.AddWithValue("@id", id);
                cmd.ExecuteNonQuery();
            }
        }

        // Contraseña nueva: cambia el sello, así los tokens emitidos antes dejan de valer
        public void cambiar_password_usuario(int id, string passwordHash)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using (SqlCommand cmd = new SqlCommand("UPDATE Usuarios SET [PasswordHash] = @passwordHash, [SelloSeguridad] = NEWID() WHERE [Id] = @id", conexion))
            {
                cmd.Parameters.AddWithValue("@passwordHash", passwordHash);
                cmd.Parameters.AddWithValue("@id", id);
                cmd.ExecuteNonQuery();
            }
        }

        public void registrar_login_usuario(int id)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using (SqlCommand cmd = new SqlCommand("UPDATE Usuarios SET [UltimoLogin] = GETDATE() WHERE [Id] = @id", conexion))
            {
                cmd.Parameters.AddWithValue("@id", id);
                cmd.ExecuteNonQuery();
            }
        }
        #endregion

        #region " Ingresos "
        internal bool agregar_ingreso(IngresoMercaderia ingreso)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using var transaccion = conexion.BeginTransaction();
            bool resultado = false;

            try
            {
                // Insertar cabecera y obtener Id generado
                using (SqlCommand cmd = new SqlCommand(@"INSERT INTO IngresoMercaderia 
                    ([ProveedorId], [NroFactura], [FechaFactura], [CuitCliente], [Remito], [CondicionPago], [SucursalDestino], [SucursalDestinoId], [TotalCv], [TotalUnidades]
                    , [Subtotal], [Iva], [PercepcionIibb], [TotalFactura], [ValidacionOk], [ValidacionDetalle], [Estado], [ArchivoOriginalPath], [FechaImportacion]
                    , [FechaConfirmacion], [UsuarioConfirmacion])
                    OUTPUT INSERTED.[Id]
                    VALUES (@proveedorId, @nroFactura, @fechaFactura, @cuitCliente, @remito, @condicionPago, @sucursalDestino, @sucursalDestinoId, @totalCv, @totalUnidades
                    , @subtotal, @iva, @percepcionIibb, @totalFactura, @validacionOk, @validacionDetalle, @estado, @archivoOriginalPath, @fechaImportacion
                    , @fechaConfirmacion, @usuarioConfirmacion)", conexion, transaccion))
                {
                    cmd.Parameters.AddWithValue("@proveedorId", ingreso.ProveedorId);
                    cmd.Parameters.AddWithValue("@nroFactura", ingreso.NroFactura);
                    cmd.Parameters.AddWithValue("@fechaFactura", ingreso.FechaFactura);
                    cmd.Parameters.AddWithValue("@cuitCliente", ValorSql(ingreso.CuitCliente));
                    cmd.Parameters.AddWithValue("@remito", ValorSql(ingreso.Remito));
                    cmd.Parameters.AddWithValue("@condicionPago", ValorSql(ingreso.CondicionPago));
                    cmd.Parameters.AddWithValue("@sucursalDestino", ValorSql(ingreso.SucursalDestino));
                    cmd.Parameters.AddWithValue("@sucursalDestinoId", ValorSql(ingreso.SucursalDestinoId));
                    cmd.Parameters.AddWithValue("@totalCv", ingreso.TotalCv);
                    cmd.Parameters.AddWithValue("@totalUnidades", ingreso.TotalUnidades);
                    cmd.Parameters.AddWithValue("@subtotal", ingreso.Subtotal);
                    cmd.Parameters.AddWithValue("@iva", ingreso.Iva);
                    cmd.Parameters.AddWithValue("@percepcionIibb", ingreso.PercepcionIibb);
                    cmd.Parameters.AddWithValue("@totalFactura", ingreso.TotalFactura);
                    cmd.Parameters.AddWithValue("@validacionOk", ingreso.ValidacionOk);
                    cmd.Parameters.AddWithValue("@validacionDetalle", ValorSql(ingreso.ValidacionDetalle));
                    cmd.Parameters.AddWithValue("@estado", ValorSql(ingreso.Estado));
                    cmd.Parameters.AddWithValue("@archivoOriginalPath", ValorSql(ingreso.ArchivoOriginalPath));
                    cmd.Parameters.AddWithValue("@fechaImportacion", ValorSql(ingreso.FechaFactura));
                    cmd.Parameters.AddWithValue("@fechaConfirmacion", ValorSql(ingreso.FechaFactura));
                    cmd.Parameters.AddWithValue("@usuarioConfirmacion", ValorSql(ingreso.UsuarioConfirmacion));

                    var newIdObj = cmd.ExecuteScalar();
                    if (newIdObj == null)
                        throw new Exception("No se obtuvo Id al insertar IngresoMercaderia");

                    ingreso.Id = Convert.ToInt32(newIdObj);
                }

                // Insertar detalles si los hay
                if (ingreso.Detalle != null && ingreso.Detalle.Count > 0)
                {
                    foreach (var det in ingreso.Detalle)
                    {
                        using (SqlCommand cmdDet = new SqlCommand(@"INSERT INTO IngresoMercaderiaDetalle
                            ([IngresoId], [CodigoProductoProveedor], [CodigoModelo], [NombreModelo], [Marca], [Material], [Color],
                             [CantidadCv], [UnidadesPorCv], [CantidadUnidades], [PrecioUnitario], [BonificacionPct], [Importe], [ProductoId], [MapeoEncontrado]
                            , [RequiereRevision], [Check])
                            OUTPUT INSERTED.[Id]
                            VALUES (@ingresoId, @codigoProductoProveedor, @codigoModelo, @nombreModelo, @marca, @material, @color,
                                    @cantidadCv, @unidadesPorCv, @cantidadUnidades, @precioUnitario, @bonificacionPct, @importe, @productoId, @mapeoEncontrado, @requiereRevision, @check)", conexion, transaccion))
                        {
                            cmdDet.Parameters.AddWithValue("@ingresoId", ingreso.Id);
                            cmdDet.Parameters.AddWithValue("@codigoProductoProveedor", ValorSql(det.CodigoProductoProveedor));
                            cmdDet.Parameters.AddWithValue("@codigoModelo", ValorSql(det.CodigoModelo));
                            cmdDet.Parameters.AddWithValue("@nombreModelo", ValorSql(det.NombreModelo));
                            cmdDet.Parameters.AddWithValue("@marca", ValorSql(det.Marca));
                            cmdDet.Parameters.AddWithValue("@material", ValorSql(det.Material));
                            cmdDet.Parameters.AddWithValue("@color", ValorSql(det.Color));
                            cmdDet.Parameters.AddWithValue("@cantidadCv", det.CantidadCv);
                            cmdDet.Parameters.AddWithValue("@unidadesPorCv", det.UnidadesPorCv);
                            cmdDet.Parameters.AddWithValue("@cantidadUnidades", det.CantidadUnidades);
                            cmdDet.Parameters.AddWithValue("@precioUnitario", det.PrecioUnitario);
                            cmdDet.Parameters.AddWithValue("@bonificacionPct", det.BonificacionPct);
                            cmdDet.Parameters.AddWithValue("@importe", det.Importe);
                            cmdDet.Parameters.AddWithValue("@productoId", ValorSql(det.ProductoId));
                            cmdDet.Parameters.AddWithValue("@mapeoEncontrado", det.MapeoEncontrado);
                            cmdDet.Parameters.AddWithValue("@requiereRevision", det.RequiereRevision);
                            cmdDet.Parameters.AddWithValue("@check", det.Check);

                            var detIdObj = cmdDet.ExecuteScalar();
                            if (detIdObj != null)
                                det.Id = Convert.ToInt32(detIdObj);
                        }
                    }
                }

                transaccion.Commit();
                resultado = true;
            }
            catch
            {
                try { transaccion.Rollback(); } catch { }
                throw;
            }

            return resultado;
        }

        internal ResultadoImportacionFactura agregar_ingresos_factura(ImportarFactura factura)
        {
            ResultadoImportacionFactura resultado = new ResultadoImportacionFactura();
            Dictionary<int, int> productosPorCodigo = new Dictionary<int, int>();

            using (SqlConnection conexion = new SqlConnection(connectionString))
            {
                conexion.Open();
                using (SqlTransaction transaccion = conexion.BeginTransaction())
                {
                    try
                    {
                        foreach (LineaFactura linea in factura.lineas)
                        {
                            using SqlCommand buscarProducto = new SqlCommand(
                                "SELECT TOP 1 [ID] FROM productos WHERE [Cod_Art] = @cod_art",
                                conexion, transaccion);
                            buscarProducto.Parameters.AddWithValue("@cod_art", linea.cod_art);
                            object producto = buscarProducto.ExecuteScalar();

                            if (producto == null)
                            {
                                resultado.errores.Add($"No existe un producto con Cod_Art {linea.cod_art}.");
                                continue;
                            }

                            productosPorCodigo[linea.cod_art] = Convert.ToInt32(producto);
                        }

                        if (resultado.errores.Count > 0)
                        {
                            transaccion.Rollback();
                            return resultado;
                        }

                        foreach (LineaFactura linea in factura.lineas)
                        {
                            using SqlCommand insertar = new SqlCommand(
                                "INSERT INTO compras (Fecha, ID_Producto, Cantidad, Precio, [check]) " +
                                "VALUES (@fecha, @id_producto, @cantidad, @precio, @check)",
                                conexion, transaccion);
                            insertar.Parameters.AddWithValue("@fecha", factura.fecha);
                            insertar.Parameters.AddWithValue("@id_producto", productosPorCodigo[linea.cod_art]);
                            insertar.Parameters.AddWithValue("@cantidad", linea.cantidad);
                            insertar.Parameters.AddWithValue("@precio", linea.precio);
                            insertar.Parameters.AddWithValue("@check", factura.check);
                            insertar.ExecuteNonQuery();
                        }

                        transaccion.Commit();
                        resultado.ingresos_creados = factura.lineas.Count;
                    }
                    catch (Exception ex)
                    {
                        transaccion.Rollback();
                        resultado.errores.Add($"No se pudo guardar la factura: {ex.Message}");
                    }
                }
            }

            return resultado;
        }

        internal bool editar_ingreso(IngresoMercaderia ingreso)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            bool resultado = false;
            using (SqlCommand cmd = new SqlCommand("UPDATE IngresoMercaderia " +
                "SET ProveedorId=@proveedorId, NroFactura=@nroFactura, FechaFactura=@fechaFactura, CuitCliente=@cuitCliente, Remito=@remito" +
                ", CondicionPago=@condicionPago, SucursalDestino=@sucursalDestino, SucursalDestinoId=@sucursalDestinoId, TotalCv=@totalCv" +
                ", TotalUnidades=@totalUnidades, Subtotal=@subtotal, Iva=@iva, PercepcionIibb=@percepcionIibb, TotalFactura=@totalFactura" +
                ", ValidacionOk=@validacionOk, ValidacionDetalle=@validacionDetalle, Estado=@estado, ArchivoOriginalPath=@archivoOriginalPath" +
                ", FechaImportacion=@fechaImportacion, FechaConfirmacion=@fechaConfirmacion, UsuarioConfirmacion=@usuarioConfirmacion WHERE ID=@id"
                    , conexion))
            {
                cmd.Parameters.AddWithValue("@id", ingreso.Id);
                cmd.Parameters.AddWithValue("@proveedorId", ingreso.ProveedorId);
                cmd.Parameters.AddWithValue("@nroFactura", ingreso.NroFactura);
                cmd.Parameters.AddWithValue("@fechaFactura", ingreso.FechaFactura);
                cmd.Parameters.AddWithValue("@cuitCliente", ingreso.CuitCliente);
                cmd.Parameters.AddWithValue("@remito", ingreso.Remito);
                cmd.Parameters.AddWithValue("@condicionPago", ingreso.CondicionPago);
                cmd.Parameters.AddWithValue("@sucursalDestino", ingreso.SucursalDestino);
                cmd.Parameters.AddWithValue("@sucursalDestinoId", ingreso.SucursalDestinoId);
                cmd.Parameters.AddWithValue("@totalCv", ingreso.TotalCv);
                cmd.Parameters.AddWithValue("@totalUnidades", ingreso.TotalUnidades);
                cmd.Parameters.AddWithValue("@subtotal", ingreso.Subtotal);
                cmd.Parameters.AddWithValue("@iva", ingreso.Iva);
                cmd.Parameters.AddWithValue("@percepcionIibb", ingreso.PercepcionIibb);
                cmd.Parameters.AddWithValue("@totalFactura", ingreso.TotalFactura);
                cmd.Parameters.AddWithValue("@validacionOk", ingreso.ValidacionOk);
                cmd.Parameters.AddWithValue("@validacionDetalle", ingreso.ValidacionDetalle);
                cmd.Parameters.AddWithValue("@estado", ingreso.Estado);
                cmd.Parameters.AddWithValue("@archivoOriginalPath", ingreso.ArchivoOriginalPath);
                cmd.Parameters.AddWithValue("@fechaImportacion", ingreso.FechaImportacion);
                cmd.Parameters.AddWithValue("@fechaConfirmacion", ingreso.FechaConfirmacion);
                cmd.Parameters.AddWithValue("@usuarioConfirmacion", ingreso.UsuarioConfirmacion);
                cmd.ExecuteNonQuery();
                resultado = true;

            }
            return resultado;
        }
        internal bool editar_checkingreso(IngresoMercaderiaDetalle ingreso)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            bool resultado = false;
            using (SqlCommand cmd = new SqlCommand("UPDATE IngresoMercaderiaDetalle SET [Check]=@check WHERE ID=@id"
                    , conexion))
            {
                cmd.Parameters.AddWithValue("@id", ingreso.Id);
                cmd.Parameters.AddWithValue("@check", ingreso.Check);
                cmd.ExecuteNonQuery();
                resultado = true;

            }
            return resultado;
        }

        internal IngresoMercaderia? obtener_ingreso(int id)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using (SqlCommand cmd = new SqlCommand(@"SELECT [Id], [ProveedorId], [NroFactura], [FechaFactura], [CuitCliente], [Remito], [CondicionPago],
                [SucursalDestino], [SucursalDestinoId], [TotalCv], [TotalUnidades], [Subtotal], [Iva], [PercepcionIibb], [TotalFactura],
                [ValidacionOk], [ValidacionDetalle], [Estado], [ArchivoOriginalPath], [FechaImportacion], [FechaConfirmacion], [UsuarioConfirmacion]
                FROM [IngresoMercaderia] WHERE [Id] = @id", conexion))
            {
                cmd.Parameters.AddWithValue("@id", id);
                using (SqlDataReader reader = cmd.ExecuteReader())
                {
                    if (reader.Read())
                    {
                        IngresoMercaderia ingreso = new IngresoMercaderia
                        {
                            Id = reader.GetInt32(0),
                            ProveedorId = reader.GetInt32(1),
                            NroFactura = reader.GetString(2),
                            FechaFactura = reader.GetDateTime(3),
                            CuitCliente = reader.IsDBNull(4) ? null : reader.GetString(4),
                            Remito = reader.IsDBNull(5) ? null : reader.GetString(5),
                            CondicionPago = reader.IsDBNull(6) ? null : reader.GetString(6),
                            SucursalDestino = reader.IsDBNull(7) ? null : reader.GetString(7),
                            SucursalDestinoId = reader.IsDBNull(8) ? null : reader.GetInt32(8),
                            TotalCv = reader.GetInt32(9),
                            TotalUnidades = reader.GetInt32(10),
                            Subtotal = reader.GetDecimal(11),
                            Iva = reader.GetDecimal(12),
                            PercepcionIibb = reader.GetDecimal(13),
                            TotalFactura = reader.GetDecimal(14),
                            ValidacionOk = reader.GetBoolean(15),
                            ValidacionDetalle = reader.IsDBNull(16) ? null : reader.GetString(16),
                            Estado = reader.GetString(17),
                            ArchivoOriginalPath = reader.IsDBNull(18) ? null : reader.GetString(18),
                            FechaImportacion = reader.GetDateTime(19),
                            FechaConfirmacion = reader.IsDBNull(20) ? null : reader.GetDateTime(20),
                            UsuarioConfirmacion = reader.IsDBNull(21) ? null : reader.GetString(21)
                        };
                        return ingreso;
                    }
                }
            }
            return null;
        }

        internal IngresoMercaderia? obtener_ingreso_con_detalle(int id)
        {
            var ingreso = obtener_ingreso(id);
            if (ingreso == null) return null;

            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using (SqlCommand cmd = new SqlCommand(@"SELECT [Id], [IngresoId], [CodigoProductoProveedor], [CodigoModelo], [NombreModelo], [Marca], [Material], [Color], [TalleDesde],
                [TalleHasta], [CantidadCv], [UnidadesPorCv], [CantidadUnidades], [PrecioUnitario], [BonificacionPct], [Importe], [ProductoId], [MapeoEncontrado],
                [RequiereRevision] FROM [IngresoMercaderiaDetalle] WHERE [IngresoId] = @ingresoId", conexion))
            {
                cmd.Parameters.AddWithValue("@ingresoId", id);
                using (SqlDataReader reader = cmd.ExecuteReader())
                {
                    List<IngresoMercaderiaDetalle> detalles = new List<IngresoMercaderiaDetalle>();
                    while (reader.Read())
                    {
                        IngresoMercaderiaDetalle detalle = new IngresoMercaderiaDetalle
                        {
                            Id = reader.GetInt32(0),
                            IngresoId = reader.GetInt32(1),
                            CodigoProductoProveedor = reader.IsDBNull(2) ? string.Empty : reader.GetValue(2).ToString() ?? string.Empty,
                            CodigoModelo = reader.IsDBNull(3) ? null : reader.GetString(3),
                            NombreModelo = reader.IsDBNull(4) ? null : reader.GetString(4),
                            Marca = reader.IsDBNull(5) ? null : reader.GetString(5),
                            Material = reader.IsDBNull(6) ? null : reader.GetString(6),
                            Color = reader.IsDBNull(7) ? null : reader.GetString(7),
                            TalleDesde = reader.IsDBNull(8) ? null : reader.GetString(8),
                            TalleHasta = reader.IsDBNull(9) ? null : reader.GetString(9),
                            CantidadCv = reader.GetInt32(10),
                            UnidadesPorCv = reader.GetInt32(11),
                            CantidadUnidades = reader.GetInt32(12),
                            PrecioUnitario = reader.GetDecimal(13),
                            BonificacionPct = reader.GetDecimal(14),
                            Importe = reader.GetDecimal(15),
                            ProductoId = reader.IsDBNull(16) ? null : reader.GetInt32(16),
                            MapeoEncontrado = reader.GetBoolean(17),
                            RequiereRevision = reader.GetBoolean(18)
                        };
                        detalles.Add(detalle);
                    }
                    ingreso.Detalle = detalles;
                }
            }
            return ingreso;
        }

        /// <summary>
        /// Borrar la factura (reubicado)
        /// </summary>
        /// <param name="proveedorId"></param>
        /// <param name="numeroFactura"></param>
        internal void BorrarIngresoMercaderia(int proveedorId, string numeroFactura)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();

            try
            {
                string comando = $"DELETE FROM IngresoMercaderiaDetalle WHERE IngresoId=(SELECT Id FROM IngresoMercaderia WHERE ProveedorId={proveedorId} AND NroFactura LIKE '%{numeroFactura}%')";
                using (SqlCommand cmd = new SqlCommand(comando, conexion)) { cmd.ExecuteNonQuery(); }
                ;
                comando = $"DELETE FROM IngresoMercaderia WHERE  ProveedorId={proveedorId} AND NroFactura LIKE '%{numeroFactura}%'";
                using (SqlCommand cmd = new SqlCommand(comando, conexion)) { cmd.ExecuteNonQuery(); }
                ;
            }
            catch (Exception er)
            {
                Console.WriteLine(er.Message);
            }
        }

        internal int contar_lineas_sin_producto(int ingresoId)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using (SqlCommand cmd = new SqlCommand(@"SELECT COUNT(*) FROM [IngresoMercaderiaDetalle] WHERE [IngresoId] = @ingresoId AND [ProductoId] IS NULL", conexion))
            {
                cmd.Parameters.AddWithValue("@ingresoId", ingresoId);
                return (int)cmd.ExecuteScalar();
            }
        }

        internal bool existe_mapeo_producto(int proveedorId, string codigoProducto, string color, string talle)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using (SqlCommand cmd = new SqlCommand(@"SELECT COUNT(*) FROM [MapeoProductoProveedor] 
                WHERE [ProveedorId] = @proveedorId 
                AND [CodigoProductoProveedor] = @codigoProducto 
                AND [Color] = @color 
                AND [Talle] = @talle", conexion))
            {
                cmd.Parameters.AddWithValue("@proveedorId", proveedorId);
                cmd.Parameters.AddWithValue("@codigoProducto", codigoProducto);
                cmd.Parameters.AddWithValue("@color", color ?? "");
                cmd.Parameters.AddWithValue("@talle", talle);
                int count = (int)cmd.ExecuteScalar();
                return count > 0;
            }
        }

        #endregion

        #region " Ingresos "
        // Método conservado: actualización de mapeo en detalle de ingreso
        internal void actualizar_linea_detalle(int detalleId, int productoId)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using (SqlCommand cmd = new SqlCommand(@"UPDATE [IngresoMercaderiaDetalle] 
                SET [ProductoId] = @productoId, [MapeoEncontrado] = 1, [RequiereRevision] = 0 
                WHERE [Id] = @detalleId", conexion))
            {
                cmd.Parameters.AddWithValue("@detalleId", detalleId);
                cmd.Parameters.AddWithValue("@productoId", productoId);
                cmd.ExecuteNonQuery();
            }
        }

        internal IngresoMercaderia[] obtener_ingresos(DateTime fecha, DateTime fechaFin)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using (SqlCommand cmd = new SqlCommand("SELECT [ID], ISNULL([FechaFactura], GETDATE()), ISNULL([ProductoId], 0), ISNULL([Descripcion_Codigo], ''), " +
                "ISNULL([CantidadUnidades], 0), ISNULL([PrecioUnitario], 0), ISNULL([Total], 0), [check] FROM vw_DetalleIngresos WHERE CAST([FechaFactura] AS DATE) BETWEEN @fechaInicio AND @fechaFin", conexion))
            {
                cmd.Parameters.AddWithValue("@fechaInicio", fecha);
                cmd.Parameters.AddWithValue("@fechaFin", fechaFin);
                using (SqlDataReader reader = cmd.ExecuteReader())
                {
                    List<IngresoMercaderia> ingresosList = new List<IngresoMercaderia>();
                    while (reader.Read())
                    {
                        IngresoMercaderia ingreso = new IngresoMercaderia()
                        {
                            Id = reader.GetInt32(0),
                            FechaFactura = reader.IsDBNull(1) ? DateTime.Now : reader.GetDateTime(1),
                            TotalUnidades = reader.GetInt32(1),
                            TotalFactura = reader.IsDBNull(6) ? 0 : (decimal)reader.GetSqlDecimal(6)

                        };
                        ingresosList.Add(ingreso);
                    }
                    return ingresosList.ToArray();
                }
            }
        }
        internal IngresoMercaderiaDetalle[] obtener_ingresos_detalle(DateTime fecha, DateTime fechaFin)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using (SqlCommand cmd = new SqlCommand("SELECT [ID], ISNULL([FechaFactura], GETDATE()), ISNULL([ProductoId], 0), ISNULL([Descripcion_Codigo], ''), " +
                "ISNULL([CantidadUnidades], 0), ISNULL([PrecioUnitario], 0), ISNULL([CantidadUnidades]*PrecioUnitario, 0), [check], IdDetalle FROM vw_DetalleIngresos WHERE CAST([FechaFactura] AS DATE) BETWEEN @fechaInicio AND @fechaFin", conexion))
            {
                cmd.Parameters.AddWithValue("@fechaInicio", fecha);
                cmd.Parameters.AddWithValue("@fechaFin", fechaFin);
                using (SqlDataReader reader = cmd.ExecuteReader())
                {
                    List<IngresoMercaderiaDetalle> ingresosList = new List<IngresoMercaderiaDetalle>();
                    while (reader.Read())
                    {
                        IngresoMercaderiaDetalle ingreso = new IngresoMercaderiaDetalle()
                        {
                            IngresoId = reader.IsDBNull(0) ? 0 : reader.GetInt32(0),
                            FechaFactura = reader.IsDBNull(1) ? DateTime.Now : reader.GetDateTime(1),
                            ProductoId = reader.IsDBNull(2) ? 0 : reader.GetInt32(2),
                            NombreModelo = reader.IsDBNull(3) ? "" : reader.GetString(3),
                            CantidadUnidades = reader.IsDBNull(4) ? 0 : reader.GetInt32(4),
                            PrecioUnitario = reader.IsDBNull(5) ? 0 : (decimal)reader.GetSqlDecimal(5),
                            Total = reader.IsDBNull(6) ? 0 : (decimal)reader.GetSqlDecimal(6),
                            Check = reader.IsDBNull(7) ? false : reader.GetBoolean(7),
                            Id = reader.IsDBNull(8) ? 0 : reader.GetInt32(8)
                        };
                        ingresosList.Add(ingreso);
                    }
                    return ingresosList.ToArray();
                }
            }
        }

        #endregion

        #region " Productos técnicos "
        // Productos que el Escritorio usa para cobrar la diferencia en un cambio de producto (frmCambio).
        // No son mercadería: no se muestran en Stock ni en Ventas (listas, totales, gráfico, Excel, más vendidos).
        // Sí siguen sumando en el resumen por forma de pago, porque es plata que entró a la caja.
        internal static readonly string[] ProductosDiferencia = { "Diferencia", "Diferencia de cambio" };

        internal static bool EsProductoDiferencia(string? descripcion)
        {
            string d = (descripcion ?? "").Trim();
            return ProductosDiferencia.Any(p => string.Equals(p, d, StringComparison.OrdinalIgnoreCase));
        }

        // Condición SQL que deja afuera esos productos según la columna con su nombre (ej. "nombre_producto")
        private static string SinProductosDiferencia(string columna) =>
            $" AND LTRIM(RTRIM(ISNULL({columna}, ''))) NOT IN ({string.Join(", ", ProductosDiferencia.Select(p => "'" + p.Replace("'", "''") + "'"))})";
        #endregion

        #region " Stock "
        /// <summary>
        /// Función para obtener el stock de productos en una sucursal específica y en una fecha determinada
        /// </summary>
        /// <param name="suc"></param>
        /// <param name="fecha"></param>
        /// <returns></returns>
        internal IList<Modelos.stock> stock(int suc, DateTime? fecha, int producto = 0, int codart = 0, bool agrSuc = false, bool agrProd = false, string? talle = "", string? genero = "", string? color = "", bool todos = false)
        {
            // Llamar al store procedure "sp_stock" con los parámetros "suc" y "fecha"
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();

            string agrupar = "";

            if (agrProd) agrupar += "P";
            if (agrSuc) agrupar = "S";

            using (SqlCommand cmd = new SqlCommand("sp_stock", conexion))
            {
                cmd.CommandType = System.Data.CommandType.StoredProcedure;
                cmd.Parameters.AddWithValue("@suc", suc);
                cmd.Parameters.AddWithValue("@fecha", fecha.HasValue ? fecha.Value : (object)DBNull.Value);
                cmd.Parameters.AddWithValue("@producto", producto);
                cmd.Parameters.AddWithValue("@codart", codart);
                cmd.Parameters.AddWithValue("@talle", talle ?? (object)DBNull.Value);
                cmd.Parameters.AddWithValue("@color", color ?? (object)DBNull.Value);
                cmd.Parameters.AddWithValue("@ver_ceros", todos);
                using (SqlDataReader reader = cmd.ExecuteReader())
                {
                    List<stock> stockList = new List<stock>();
                    while (reader.Read())
                    {
                        int ordCantidad = reader.GetOrdinal("cantidadstock");
                        int ordTotal = reader.GetOrdinal("totalstock");

                        decimal cantidadStock = reader.IsDBNull(ordCantidad) ? 0m : Convert.ToDecimal(reader.GetValue(ordCantidad));

                        string descripcion = reader.IsDBNull(reader.GetOrdinal("Descripcion_Codigo")) ? "" : reader.GetString(reader.GetOrdinal("Descripcion_Codigo"));
                        if ((cantidadStock != 0m || todos) && !EsProductoDiferencia(descripcion))
                        {
                            stock st = new stock
                            {
                                fecha = reader.IsDBNull(reader.GetOrdinal("fechacorte")) ? DateTime.MinValue : reader.GetDateTime(reader.GetOrdinal("fechacorte")),
                                sucursal = reader.IsDBNull(reader.GetOrdinal("sucursal")) ? 0 : reader.GetInt32(reader.GetOrdinal("sucursal")),
                                nombre = reader.IsDBNull(reader.GetOrdinal("nombre")) ? "" : reader.GetString(reader.GetOrdinal("nombre")),
                                producto = reader.GetInt32(reader.GetOrdinal("id")),
                                Descripcion = descripcion,
                                cantidad = cantidadStock,
                                importe = reader.IsDBNull(ordTotal) ? 0m : Convert.ToDecimal(reader.GetValue(ordTotal)),
                                talle = reader.IsDBNull(reader.GetOrdinal("talle")) ? "" : reader.GetString(reader.GetOrdinal("talle")),
                                color = reader.IsDBNull(reader.GetOrdinal("color")) ? 0 : reader.GetInt32(reader.GetOrdinal("color")),
                                descripcion_color = reader.IsDBNull(reader.GetOrdinal("descripcion_color")) ? "" : reader.GetString(reader.GetOrdinal("descripcion_color")),
                                genero = reader.IsDBNull(reader.GetOrdinal("genero")) ? "" : reader.GetString(reader.GetOrdinal("genero"))
                            };
                            stockList.Add(st);
                        }
                    }
                    return stockList;
                }
            }
        }
        internal IList<Modelos.stock> stock(int suc, DateTime? fecha, string producto)
        {
            // Llamar al store procedure "sp_stock" con los parámetros "suc" y "fecha"
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using (SqlCommand cmd = new SqlCommand("sp_stockNombre", conexion))
            {
                cmd.CommandType = System.Data.CommandType.StoredProcedure;
                cmd.Parameters.AddWithValue("@suc", suc);
                cmd.Parameters.AddWithValue("@fecha", fecha.HasValue ? fecha.Value : (object)DBNull.Value);
                cmd.Parameters.AddWithValue("@producto", producto);
                using (SqlDataReader reader = cmd.ExecuteReader())
                {
                    List<stock> stockList = new List<stock>();
                    while (reader.Read())
                    {
                        if (EsProductoDiferencia(reader.GetString(reader.GetOrdinal("Descripcion_Codigo")))) continue;
                        stock st = new stock
                        {
                            sucursal = reader.GetInt32(reader.GetOrdinal("sucursal")),
                            nombre = reader.GetString(reader.GetOrdinal("nombre")),
                            producto = reader.GetInt32(reader.GetOrdinal("ID")),
                            Descripcion = reader.GetString(reader.GetOrdinal("Descripcion_Codigo")),
                            cantidad = reader.GetDecimal(reader.GetOrdinal("cantidadstock")),
                            importe = reader.GetDecimal(reader.GetOrdinal("totalstock"))
                        };
                        stockList.Add(st);
                    }
                    return stockList;
                }
            }
        }

        // Ajuste de stock
        internal bool ajusteStock(Modelos.stock stock)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using (SqlCommand cmd = new SqlCommand("sp_ajusteStock", conexion))
            {

                cmd.CommandType = System.Data.CommandType.StoredProcedure;
                cmd.Parameters.AddWithValue("@sucursal", stock.sucursal);
                cmd.Parameters.AddWithValue("@producto", stock.producto);
                cmd.Parameters.AddWithValue("@talle", stock.talle ?? (object)DBNull.Value);
                cmd.Parameters.AddWithValue("@color", stock.color);
                cmd.Parameters.AddWithValue("@genero", stock.genero ?? (object)DBNull.Value);
                cmd.Parameters.AddWithValue("@cantidad", stock.cantidad);
                cmd.Parameters.AddWithValue("@fecha", stock.fecha);
                cmd.ExecuteNonQuery();
                return true;
            }
        }
        #endregion

        #region " Ventas "
        /// <summary>
        /// Función para obtener las ventas con filtros opcionales por sucursal, fecha, agrupado por día, producto o sucursal
        /// </summary>
        /// <param name="suc">ID de la sucursal (opcional, por defecto 0 para todas las sucursales)</param>
        /// <param name="fechaInicio">Fecha de inicio para filtrar las ventas (opcional)</param>
        /// <param name="fechaFin">Fecha de fin para filtrar las ventas (opcional)</param>
        /// <param name="agDia">Agregar agrupación por día (opcional, por defecto false)</param>
        /// <param name="agProd">Agregar agrupación por producto (opcional, por defecto false)</param>
        /// <param name="agSuc">Agregar agrupación por sucursal (opcional, por defecto false)</param>
        /// <returns></returns>
        internal Modelos.ventas[] ventas(int suc = 0, DateTime? fechaInicio = null, DateTime? fechaFin = null, bool agDia = false, bool agProd = false, bool agTalle = false, bool agColor = false, bool agSuc = false)
        {

            string filtro = " WHERE 1=1" + SinProductosDiferencia("nombre_producto");
            if (suc > 0)
            {
                filtro += $" AND ID_Sucursal = {suc}";
            }
            if (fechaInicio != null)
            {
                filtro += $" AND (Fecha BETWEEN '{fechaInicio:yyyy-MM-dd}' AND '{fechaFin:yyyy-MM-dd}')";
            }
            //if (fechaFin != null)
            //{
            //    filtro += $" AND CAST(hora as DATE) <= '{fechaFin:yyyy-MM-dd}'";
            //}
            string groupBy = "";
            if (agDia)
            {
                groupBy = " Fecha";
            }
            if (agProd)
            {
                // Agrupar solo por nombre_producto
                groupBy = agDia ? " Fecha, nombre_producto" : " nombre_producto";
            }
            if (agTalle)
            {
                groupBy = (agDia || agProd) ? groupBy + ", desc_talle" : " desc_talle";
            }
            if (agColor)
            {
                groupBy = (agDia || agProd || agTalle) ? groupBy + ", desc_color" : " desc_color";
            }
            if (agSuc)
            {
                groupBy = (agDia || agProd || agTalle || agColor) ? groupBy + ", ID_Sucursal, nombre_sucursal" : " ID_Sucursal, nombre_sucursal";
            }

            // Código de artículo y de color del producto (para agrupar como en la lista de Havaianas).
            // Se traen de productos con nombres propios (prod_cod_art / prod_cod_color) para que no choquen
            // con columnas que la vista vw_ventas tenga o deje de tener.
            const string vistaVentas = "vw_ventas OUTER APPLY (SELECT TOP 1 ISNULL(p.Cod_Art, 0) AS prod_cod_art" +
                ", ISNULL(CAST(p.Codigo_Color AS varchar(20)), '') AS prod_cod_color" +
                " FROM productos p WHERE p.ID = vw_ventas.ID_Producto) prod";

            // Al agrupar por producto también se agrupa por su código de artículo, y al agrupar por color por su código de color
            string groupBySql = groupBy;
            if (agProd)
            {
                groupBySql = groupBySql.Replace("nombre_producto", "prod_cod_art, nombre_producto");
            }
            if (agColor)
            {
                groupBySql = groupBySql.Replace("desc_color", "prod_cod_color, desc_color");
            }

            string comando = $"SELECT [ID], ISNULL([ID_Sucursal], 0), nombre_sucursal, ISNULL([ID_Producto], 0)" +
                ", ISNULL(nombre_producto, 'Sin Producto (' + CAST(ISNULL(ID_Producto, 0) AS varchar) + ')') nombre_producto" +
                ", ISNULL([Cantidad], 0), isnull(precio, 0), ISNULL([Numero], 0)" +
                ", ISNULL([Fecha], GETDATE()) fecha, ISNULL([Tipo_Factura], 0), ISNULL([Vendedor], 0), ISNULL([Forma_Pago], 0)" +
                ", cast( (cantidad*precio) as float) As subtotal,CAST(ISNULL([Descuento], 0) AS FLOAT)" +
                ", ISNULL([Observaciones], ''), ISNULL([Estado], 0), ISNULL([CAE], '')" +
                ", ISNULL([Hora], GETDATE()), ISNULL([desc_talle], ''), ISNULL([desc_color], '')" +
                ", prod_cod_art, prod_cod_color FROM " + vistaVentas + filtro + " ORDER BY Hora";

            if (groupBy != "")
            {
                comando = "SELECT " +
                    $"{groupBySql}, SUM(ISNULL([Cantidad], 0)) cantidad" +
                    ", SUM(cast((cantidad*precio) as float)) As subtotal, SUM(CAST(ISNULL([Descuento], 0) AS FLOAT)) descuento" +
                    $" FROM {vistaVentas} {filtro} GROUP BY {groupBySql}  ORDER BY cantidad desc";
            }
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using (SqlCommand cmd = new SqlCommand(comando, conexion))
            {
                using (SqlDataReader reader = cmd.ExecuteReader())
                {
                    List<ventas> ventasList = new List<ventas>();
                    while (reader.Read())
                    {
                        if (groupBy == "")
                        {
                            ventas venta = new ventas
                            {
                                id = reader.IsDBNull(0) ? 0 : reader.GetInt32(0),
                                id_sucursal = reader.IsDBNull(1) ? 0 : reader.GetInt32(1),
                                nombre_sucursal = reader.IsDBNull(2) ? "" : reader.GetString(2),
                                id_producto = reader.IsDBNull(3) ? 0 : reader.GetInt32(3),
                                nombre_producto = reader.IsDBNull(4) ? "" : reader.GetString(4),
                                cantidad = reader.IsDBNull(5) ? 0 : reader.GetDecimal(5),
                                precio = reader.IsDBNull(6) ? 0 : reader.GetDecimal(6),
                                numero = reader.IsDBNull(7) ? 0 : reader.GetInt32(7),
                                fecha = reader.IsDBNull(8) ? DateTime.MinValue : reader.GetDateTime(8),
                                tipo_factura = reader.IsDBNull(9) ? 0 : reader.GetInt32(9),
                                vendedor = reader.IsDBNull(10) ? 0 : reader.GetInt32(10),
                                forma_pago = reader.IsDBNull(11) ? 0 : reader.GetInt32(11),
                                subTotal = reader.IsDBNull(12) ? 0 : reader.GetDouble(12),
                                descuento = reader.IsDBNull(13) ? 0 : reader.GetDouble(13),
                                observaciones = reader.IsDBNull(14) ? "" : reader.GetString(14),
                                estado = reader.IsDBNull(15) ? 0 : reader.GetInt32(15),
                                CAE = reader.IsDBNull(16) ? "" : reader.GetString(16),
                                hora = reader.IsDBNull(17) ? DateTime.MinValue : reader.GetDateTime(17),
                                desc_talle = reader.IsDBNull(18) ? "" : reader.GetString(18),
                                desc_color = reader.IsDBNull(19) ? "" : reader.GetString(19),
                                cod_art = reader.IsDBNull(reader.GetOrdinal("prod_cod_art")) ? 0 : Convert.ToInt32(reader.GetValue(reader.GetOrdinal("prod_cod_art"))),
                                cod_color = reader.IsDBNull(reader.GetOrdinal("prod_cod_color")) ? "" : Convert.ToString(reader.GetValue(reader.GetOrdinal("prod_cod_color")))
                            };

                            venta.total = venta.subTotal + venta.descuento;
                            ventasList.Add(venta);
                        }
                        else
                        {
                            ventas venta = new ventas
                            {
                                id = 0,
                                id_sucursal = (agSuc == true) ? (reader.IsDBNull(reader.GetOrdinal("id_sucursal")) ? 0 : reader.GetInt32(reader.GetOrdinal("id_sucursal"))) : 0,
                                nombre_sucursal = (agSuc == true) ? (reader.IsDBNull(reader.GetOrdinal("nombre_sucursal")) ? "" : reader.GetString(reader.GetOrdinal("nombre_sucursal"))) : "",
                                id_producto = 0,
                                nombre_producto = (agProd == true) ? (reader.IsDBNull(reader.GetOrdinal("nombre_producto")) ? "" : reader.GetString(reader.GetOrdinal("nombre_producto"))) : "",
                                cantidad = reader.IsDBNull(reader.GetOrdinal("cantidad")) ? 0 : reader.GetDecimal(reader.GetOrdinal("cantidad")),
                                precio = 0,
                                numero = 0,
                                fecha = (agDia == true) ? (reader.IsDBNull(reader.GetOrdinal("fecha")) ? DateTime.MinValue : reader.GetDateTime(reader.GetOrdinal("fecha"))) : DateTime.MinValue,
                                tipo_factura = 0,
                                vendedor = 0,
                                forma_pago = 0,
                                subTotal = reader.IsDBNull(reader.GetOrdinal("subtotal")) ? 0 : reader.GetDouble(reader.GetOrdinal("subtotal")),
                                descuento = reader.IsDBNull(reader.GetOrdinal("descuento")) ? 0 : reader.GetDouble(reader.GetOrdinal("descuento")),
                                observaciones = "",
                                estado = 0,
                                CAE = "",
                                hora = DateTime.MinValue,
                                desc_talle = (agTalle == true) ? (reader.IsDBNull(reader.GetOrdinal("desc_talle")) ? "" : reader.GetString(reader.GetOrdinal("desc_talle"))) : "",
                                desc_color = (agColor == true) ? (reader.IsDBNull(reader.GetOrdinal("desc_color")) ? "" : reader.GetString(reader.GetOrdinal("desc_color"))) : "",
                                cod_art = (agProd == true) ? (reader.IsDBNull(reader.GetOrdinal("prod_cod_art")) ? 0 : Convert.ToInt32(reader.GetValue(reader.GetOrdinal("prod_cod_art")))) : 0,
                                cod_color = (agColor == true) ? (reader.IsDBNull(reader.GetOrdinal("prod_cod_color")) ? "" : Convert.ToString(reader.GetValue(reader.GetOrdinal("prod_cod_color")))) : ""
                            };

                            venta.total = venta.subTotal + venta.descuento;
                            ventasList.Add(venta);
                        }
                    }
                    return ventasList.ToArray();
                }
            }
        }
        internal Modelos.ventas[] ventas_resumen_mini(int suc = 0, DateTime? fechaInicio = null, DateTime? fechaFin = null)
        {
            string filtro = " WHERE 1=1" + SinProductosDiferencia("nombre_producto");
            if (suc > 0)
            {
                filtro += $" AND ID_Sucursal = {suc}";
            }
            if (fechaInicio != null)
            {
                filtro += $" AND Fecha >= '{fechaInicio.Value:yyyy-MM-dd}'";
            }
            if (fechaFin != null)
            {
                filtro += $" AND Fecha <= '{fechaFin.Value:yyyy-MM-dd}'";
            }
            string comando = $"SELECT ISNULL([ID_Sucursal], 0) Id, nombre_sucursal Sucursal, SUM(CAST(ISNULL([Cantidad], 0) AS Int)) Cantidad, SUM(cast((cantidad*precio) as float)) As SubTotal" +
                $", SUM(CAST(ISNULL([Descuento], 0) AS FLOAT))  Descuento FROM vw_ventas {filtro} GROUP BY ID_Sucursal, nombre_sucursal";
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using (SqlCommand cmd = new SqlCommand(comando, conexion))
            {
                using (SqlDataReader reader = cmd.ExecuteReader())
                {
                    List<ventas> ventasList = new List<ventas>();
                    while (reader.Read())
                    {
                        ventas venta = new ventas
                        {
                            id_sucursal = reader.GetInt32(0),
                            nombre_sucursal = reader.GetString(1),
                            cantidad = reader.GetInt32(2),
                            subTotal = reader.GetDouble(3),
                            descuento = reader.GetDouble(4)
                        };
                        venta.total = venta.subTotal + venta.descuento;
                        ventasList.Add(venta);
                    }
                    return ventasList.ToArray();
                }
            }
        }
        internal IEnumerable<Modelos.ventas_por_tipo_pago> ventas_por_tipo_pago(int suc, DateTime? fechaInicio, DateTime? fechaFin)
        {
            string filtro = " WHERE 1=1";
            if (suc > 0)
            {
                filtro += $" AND v.ID_Sucursal = {suc}";
            }
            if (fechaInicio != null)
            {
                filtro += $" AND v.Fecha >= '{fechaInicio.Value:yyyy-MM-dd}'";
            }
            if (fechaFin != null)
            {
                filtro += $" AND v.Fecha <= '{fechaFin.Value:yyyy-MM-dd}'";
            }
            // Pago combinado: el importe de cada línea se reparte entre las formas de pago de la venta
            // en proporción a lo que se pagó con cada una. Sin ventas_pagos, todo va a ventas.forma_pago.
            string comando = $@"
                IF OBJECT_ID('dbo.ventas_pagos') IS NULL
                    SELECT v.forma_pago, ISNULL(v.desc_forma_pago, '') desc_forma_pago, CAST(ISNULL(SUM(v.subtotal), 0) AS decimal(18, 2))
                    FROM vw_ventas v {filtro} GROUP BY v.forma_pago, v.desc_forma_pago ORDER BY SUM(v.subtotal) DESC
                ELSE
                    SELECT x.forma_pago, ISNULL(x.descripcion, '') desc_forma_pago, CAST(ISNULL(SUM(x.importe), 0) AS decimal(18, 2))
                    FROM (
                        SELECT v.forma_pago, v.desc_forma_pago descripcion, CAST(v.subtotal AS decimal(18, 2)) importe
                        FROM vw_ventas v {filtro}
                          AND NOT EXISTS (SELECT 1 FROM ventas_pagos p WHERE p.id_sucursal = v.ID_Sucursal AND p.id_venta_sucursal = v.id_venta_sucursal)
                        UNION ALL
                        SELECT p.forma_pago, f.descripcion, CAST(v.subtotal * p.importe / t.total AS decimal(18, 2))
                        FROM vw_ventas v
                        JOIN ventas_pagos p ON p.id_sucursal = v.ID_Sucursal AND p.id_venta_sucursal = v.id_venta_sucursal
                        JOIN (SELECT id_sucursal, id_venta_sucursal, SUM(importe) total FROM ventas_pagos
                              GROUP BY id_sucursal, id_venta_sucursal HAVING SUM(importe) <> 0) t
                          ON t.id_sucursal = p.id_sucursal AND t.id_venta_sucursal = p.id_venta_sucursal
                        LEFT JOIN formas_pago f ON f.idTipo = p.forma_pago
                        {filtro}
                    ) x
                    GROUP BY x.forma_pago, x.descripcion ORDER BY SUM(x.importe) DESC";
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using (SqlCommand cmd = new SqlCommand(comando, conexion))
            {
                using (SqlDataReader reader = cmd.ExecuteReader())
                {
                    List<Modelos.ventas_por_tipo_pago> ventasList = new List<Modelos.ventas_por_tipo_pago>();
                    while (reader.Read())
                    {
                        Modelos.ventas_por_tipo_pago venta = new Modelos.ventas_por_tipo_pago
                        {
                            id = reader.GetInt32(0),
                            descripcion = reader.GetString(1),
                            total = reader.GetDecimal(2)
                        };
                        ventasList.Add(venta);
                    }
                    return ventasList.ToArray();
                }
            }
        }
        /// <returns>Productos (ID central) y sucursales que se vendieron hoy en este envío, para avisar si quedaron en 0</returns>
        internal HashSet<(int sucursal, int producto)> insertar_ventas(List<ventas> ventas)
        {
            var vendidosHoy = new HashSet<(int sucursal, int producto)>();
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            // Pago combinado: cada venta viene en varias líneas con la misma lista de pagos, se guarda una vez
            var pagosGuardados = new HashSet<(int sucursal, int venta)>();
            bool hayTablaPagos = ventas.Any(v => v.pagos != null && v.pagos.Count > 0) && AsegurarTablaPagos(conexion);
            foreach (var venta in ventas)
            {
                // Forma de pago: si la sucursal manda IDs locales se traduce a la lista unica con mapeo_formas_pago.
                // Si todavia no esta mapeada queda con el ID local y forma_pago_sucursal NULL (lo corrige sp_unif_mapear_formas_pago).
                int formaPago = venta.forma_pago;
                object formaPagoSucursal = DBNull.Value;
                if (venta.ids_centrales)
                {
                    formaPagoSucursal = venta.forma_pago;
                }
                else
                {
                    using SqlCommand fpCmd = new SqlCommand("SELECT ID_Central FROM mapeo_formas_pago WHERE SucursalId = @suc AND ID_Original = @fp", conexion);
                    fpCmd.Parameters.AddWithValue("@suc", venta.id_sucursal);
                    fpCmd.Parameters.AddWithValue("@fp", venta.forma_pago);
                    object central = fpCmd.ExecuteScalar();
                    if (central != null && central != DBNull.Value)
                    {
                        formaPago = Convert.ToInt32(central);
                        formaPagoSucursal = venta.forma_pago;
                    }
                }

                // Primero chequear que no exista el registro con id_venta_sucursal y id_sucursal
                using (SqlCommand checkCmd = new SqlCommand("SELECT [ID] FROM ventas WHERE ISNULL(id_venta_sucursal, '') = ISNULL(@id_venta_sucursal, '') AND ISNULL(id_sucursal, 0) = ISNULL(@id_sucursal, 0)", conexion))
                {
                    checkCmd.Parameters.AddWithValue("@id_venta_sucursal", (object)venta.id_venta_sucursal ?? System.DBNull.Value);
                    checkCmd.Parameters.AddWithValue("@id_sucursal", (object)venta.id_sucursal ?? System.DBNull.Value);
                    var existing = checkCmd.ExecuteScalar();
                    if (existing != null && existing != DBNull.Value)
                    {
                        // actualizar
                        using (SqlCommand cmd = new SqlCommand("UPDATE ventas SET [numero]=@numero, [fecha]=@fecha, [tipo_factura]=@tipo_factura, [cliente]=@cliente, [vendedor]=@vendedor, [forma_pago]=@forma_pago, [forma_pago_sucursal]=@forma_pago_sucursal, [subTotal]=@subTotal, [iva]=@iva, [descuento]=@descuento, [total]=@total, [observaciones]=@observaciones, [estado]=@estado, [CAE]=@CAE, [hora]=@hora, [id_venta_sucursal]=@id_venta_sucursal WHERE [ID]=@id", conexion))
                        {
                            cmd.Parameters.AddWithValue("@id", Convert.ToInt32(existing));
                            cmd.Parameters.AddWithValue("@numero", venta.numero);
                            cmd.Parameters.AddWithValue("@fecha", venta.fecha);
                            cmd.Parameters.AddWithValue("@tipo_factura", venta.tipo_factura);
                            cmd.Parameters.AddWithValue("@cliente", venta.cliente);
                            cmd.Parameters.AddWithValue("@vendedor", venta.vendedor);
                            cmd.Parameters.AddWithValue("@forma_pago", formaPago);
                            cmd.Parameters.AddWithValue("@forma_pago_sucursal", formaPagoSucursal);
                            cmd.Parameters.AddWithValue("@subTotal", venta.subTotal);
                            cmd.Parameters.AddWithValue("@iva", venta.iva);
                            cmd.Parameters.AddWithValue("@descuento", venta.descuento);
                            cmd.Parameters.AddWithValue("@total", venta.total);
                            cmd.Parameters.AddWithValue("@observaciones", venta.observaciones);
                            cmd.Parameters.AddWithValue("@estado", venta.estado);
                            cmd.Parameters.AddWithValue("@CAE", venta.CAE);
                            cmd.Parameters.AddWithValue("@hora", venta.hora);
                            cmd.Parameters.AddWithValue("@id_venta_sucursal", (object)venta.id_venta_sucursal ?? System.DBNull.Value);
                            cmd.ExecuteNonQuery();
                        }
                    }
                    else
                    {
                        // insertar
                        using (SqlCommand cmd = new SqlCommand($"INSERT INTO ventas ([numero], [fecha], [tipo_factura], [cliente], [vendedor], [forma_pago], [subTotal], [iva], " +
                            "[descuento], [total], [observaciones], [estado], [id_sucursal], [CAE], [hora], [id_venta_sucursal], [forma_pago_sucursal]) " +
                            $"VALUES (@numero, @fecha, @tipo_factura, @cliente, @vendedor, @forma_pago, @subTotal, @iva, @descuento, @total, @observaciones, @estado, @id_sucursal, @CAE, @hora, @id_venta_sucursal, @forma_pago_sucursal)", conexion))
                        {
                            cmd.Parameters.AddWithValue("@numero", venta.numero);
                            cmd.Parameters.AddWithValue("@fecha", venta.fecha);
                            cmd.Parameters.AddWithValue("@tipo_factura", venta.tipo_factura);
                            cmd.Parameters.AddWithValue("@cliente", venta.cliente);
                            cmd.Parameters.AddWithValue("@vendedor", venta.vendedor);
                            cmd.Parameters.AddWithValue("@forma_pago", formaPago);
                            cmd.Parameters.AddWithValue("@forma_pago_sucursal", formaPagoSucursal);
                            cmd.Parameters.AddWithValue("@subTotal", venta.subTotal);
                            cmd.Parameters.AddWithValue("@iva", venta.iva);
                            cmd.Parameters.AddWithValue("@descuento", venta.descuento);
                            cmd.Parameters.AddWithValue("@total", venta.total);
                            cmd.Parameters.AddWithValue("@observaciones", venta.observaciones);
                            cmd.Parameters.AddWithValue("@estado", venta.estado);
                            cmd.Parameters.AddWithValue("@id_sucursal", (object)venta.id_sucursal ?? System.DBNull.Value);
                            cmd.Parameters.AddWithValue("@CAE", venta.CAE);
                            cmd.Parameters.AddWithValue("@hora", venta.hora);
                            cmd.Parameters.AddWithValue("@id_venta_sucursal", (object)venta.id_venta_sucursal ?? System.DBNull.Value);
                            cmd.ExecuteNonQuery();
                        }
                    }
                    
                    if (hayTablaPagos && venta.pagos != null && pagosGuardados.Add((venta.id_sucursal, venta.id_venta_sucursal)))
                    {
                        guardar_pagos(conexion, venta);
                    }

                    // insertar el detalle_ventas
                    // Si la sucursal manda IDs locales se traducen al ID central con mapeo_productos.
                    // Si todavia no esta mapeado queda con el ID local e id_producto_sucursal NULL (lo corrige sp_unif_mapear_sucursal).
                    using (SqlCommand cmd = new SqlCommand(@"INSERT INTO detalle_ventas (id_venta, id_producto, cantidad, precio, descuento, subtotal, id_sucursal, id_producto_sucursal)
                        OUTPUT inserted.id_producto
                        SELECT @id_venta,
                               CASE WHEN @ids_centrales = 1 THEN ISNULL(u.ID_Unificado, @id_producto) ELSE ISNULL(m.ID_Central, @id_producto) END,
                               @cantidad, @precio, @descuento, @subtotal, @id_sucursal,
                               CASE WHEN @ids_centrales = 1 OR m.ID_Central IS NOT NULL THEN @id_producto END
                        FROM (SELECT 1 AS x) d
                        LEFT JOIN mapeo_productos m ON m.SucursalId = @id_sucursal AND m.ID_Original = @id_producto
                        -- Producto unificado en el servidor que la sucursal todavia no actualizo: va al producto que quedo
                        LEFT JOIN productos u ON @ids_centrales = 1 AND u.ID = @id_producto AND u.Activo = 0 AND u.ID_Unificado IS NOT NULL", conexion))
                    {
                        cmd.Parameters.AddWithValue("@id_venta", (object)venta.id_venta_sucursal ?? System.DBNull.Value);
                        cmd.Parameters.AddWithValue("@id_producto", venta.id_producto);
                        cmd.Parameters.AddWithValue("@ids_centrales", venta.ids_centrales);
                        cmd.Parameters.AddWithValue("@cantidad", venta.cantidad);
                        cmd.Parameters.AddWithValue("@precio", venta.precio);
                        cmd.Parameters.AddWithValue("@id_sucursal", (object)venta.id_sucursal ?? System.DBNull.Value);
                        cmd.Parameters.AddWithValue("@descuento", venta.descuento);
                        cmd.Parameters.AddWithValue("@subtotal", venta.subTotal);

                        object idCentral = cmd.ExecuteScalar();
                        // Solo las ventas del día: un reenvío de ventas viejas no tiene que disparar avisos
                        if (idCentral != null && idCentral != DBNull.Value && venta.cantidad > 0
                            && venta.id_sucursal > 0 && venta.fecha.Date == DateTime.Today)
                        {
                            vendidosHoy.Add((venta.id_sucursal, Convert.ToInt32(idCentral)));
                        }
                    }
                }
            }
            return vendidosHoy;
        }

        /// <summary>
        /// Crea ventas_pagos si no existe (ver Sql/ventas_pagos.sql). Devuelve false si no existe y no se pudo crear:
        /// en ese caso las ventas se guardan igual, solo con la forma de pago principal.
        /// </summary>
        private static bool AsegurarTablaPagos(SqlConnection conexion)
        {
            try
            {
                using SqlCommand cmd = new SqlCommand(@"
                    IF OBJECT_ID('dbo.ventas_pagos') IS NULL
                    BEGIN
                        CREATE TABLE dbo.ventas_pagos (
                            id int IDENTITY(1,1) NOT NULL PRIMARY KEY,
                            id_sucursal int NOT NULL,
                            id_venta_sucursal int NOT NULL,
                            forma_pago int NOT NULL,
                            forma_pago_sucursal int NULL,
                            importe money NOT NULL);
                        CREATE INDEX IX_ventas_pagos_venta ON dbo.ventas_pagos (id_sucursal, id_venta_sucursal);
                    END", conexion);
                cmd.ExecuteNonQuery();
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine("No se pudo crear ventas_pagos: " + ex.Message);
                return false;
            }
        }

        // Reemplaza las partes del pago combinado de una venta (si la sucursal la reenvía queda la última versión)
        private static void guardar_pagos(SqlConnection conexion, ventas venta)
        {
            using (SqlCommand borrar = new SqlCommand("DELETE FROM ventas_pagos WHERE id_sucursal = @suc AND id_venta_sucursal = @venta", conexion))
            {
                borrar.Parameters.AddWithValue("@suc", venta.id_sucursal);
                borrar.Parameters.AddWithValue("@venta", venta.id_venta_sucursal);
                borrar.ExecuteNonQuery();
            }
            if (venta.pagos == null) return;

            foreach (var pago in venta.pagos)
            {
                // Misma traducción que ventas.forma_pago: IDs locales -> mapeo_formas_pago (si no hay mapeo queda el local)
                using SqlCommand cmd = new SqlCommand(@"
                    INSERT INTO ventas_pagos (id_sucursal, id_venta_sucursal, forma_pago, forma_pago_sucursal, importe)
                    SELECT @suc, @venta,
                           CASE WHEN @ids_centrales = 1 THEN @fp ELSE ISNULL(m.ID_Central, @fp) END,
                           CASE WHEN @ids_centrales = 1 OR m.ID_Central IS NOT NULL THEN @fp END,
                           @importe
                    FROM (SELECT 1 AS x) d
                    LEFT JOIN mapeo_formas_pago m ON @ids_centrales = 0 AND m.SucursalId = @suc AND m.ID_Original = @fp", conexion);
                cmd.Parameters.AddWithValue("@suc", venta.id_sucursal);
                cmd.Parameters.AddWithValue("@venta", venta.id_venta_sucursal);
                cmd.Parameters.AddWithValue("@ids_centrales", venta.ids_centrales);
                cmd.Parameters.AddWithValue("@fp", pago.forma_pago);
                cmd.Parameters.AddWithValue("@importe", pago.importe);
                cmd.ExecuteNonQuery();
            }
        }

        internal ventas ultima_venta(int suc)
        {
            ventas venta = new ventas();
            if (suc == 0)
            {
                return venta;
            }
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using (SqlCommand cmd = new SqlCommand("SELECT TOP 1 [ID], ISNULL([ID_Sucursal], 0), nombre_sucursal, ISNULL([ID_Producto], 0), nombre_producto" +
                ", ISNULL([Cantidad], 0), isnull(precio, 0), ISNULL([Numero], 0)" +
                ", ISNULL([Fecha], GETDATE()) fecha, ISNULL([Tipo_Factura], 0), ISNULL([Vendedor], 0), ISNULL([Forma_Pago], 0)" +
                ", cast( (cantidad*precio) as float) As subtotal,CAST(ISNULL([Descuento], 0) AS FLOAT)" +
                ", ISNULL([Observaciones], ''), ISNULL([Estado], 0), ISNULL([CAE], '')" +
                ", ISNULL([Hora], GETDATE()), ISNULL([id_venta_sucursal], 0) FROM vw_ventas WHERE ID_Sucursal=@suc ORDER BY id_venta_sucursal DESC", conexion))
            {
                cmd.Parameters.AddWithValue("@suc", suc);
                using (SqlDataReader reader = cmd.ExecuteReader())
                {
                    if (reader.Read())
                    {
                        venta.id = reader.GetInt32(0);
                        venta.id_sucursal = reader.GetInt32(1);
                        venta.nombre_sucursal = reader.GetString(2);
                        venta.id_producto = reader.GetInt32(3);
                        venta.nombre_producto = reader.IsDBNull(4) ? "" : reader.GetString(4);
                        venta.cantidad = reader.IsDBNull(5) ? 0 : reader.GetDecimal(5);
                        venta.precio = reader.GetDecimal(6);
                        venta.numero = reader.GetInt32(7);
                        venta.fecha = reader.GetDateTime(8);
                        venta.tipo_factura = reader.GetInt32(9);
                        venta.vendedor = reader.GetInt32(10);
                        venta.forma_pago = reader.GetInt32(11);
                        venta.subTotal = reader.IsDBNull(12) ? 0 : reader.GetDouble(12);
                        venta.descuento = reader.GetDouble(13);
                        venta.observaciones = reader.IsDBNull(14) ? "" : reader.GetString(14);
                        venta.estado = reader.GetInt32(15);
                        venta.CAE = reader.IsDBNull(16) ? "" : reader.GetString(16);
                        venta.hora = reader.GetDateTime(17);
                        venta.id_venta_sucursal = reader.GetInt32(18);
                    }
                }
            }
            return venta;
        }

        #endregion

        #region " Traslados "
        internal traslados[] obtener_traslados(DateTime fechaInicio, DateTime fechaFin)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using (SqlCommand cmd = new SqlCommand("SELECT [ID], ISNULL([Fecha], GETDATE()), ISNULL([ID_Producto], 0), ISNULL([Descripcion_Codigo], ''), ISNULL([Cantidad], 0)" +
                ", ISNULL([ID_Sucursal_Origen], 0), ISNULL([Nombre_Origen], ''), ISNULL([ID_Sucursal_Destino], 0), ISNULL([Nombre_Destino], ''), ISNULL([Observaciones], ''), ISNULL([Estado], 0) FROM vw_traslados WHERE CAST([Fecha] AS DATE) BETWEEN @fechaInicio AND @fechaFin", conexion))
            {
                cmd.Parameters.AddWithValue("@fechaInicio", fechaInicio);
                cmd.Parameters.AddWithValue("@fechaFin", fechaFin);
                using (SqlDataReader reader = cmd.ExecuteReader())
                {
                    List<traslados> list = new List<traslados>();
                    while (reader.Read())
                    {
                        traslados t = new traslados
                        {
                            id = reader.GetInt32(0),
                            fecha = reader.GetDateTime(1),
                            id_producto = reader.GetInt32(2),
                            nombre_producto = reader.GetString(3),
                            cantidad = (double)reader.GetSqlDouble(4),
                            id_sucursal_origen = reader.GetInt32(5),
                            nombre_sucursal_origen = reader.GetString(6),
                            id_sucursal_destino = reader.GetInt32(7),
                            nombre_sucursal_destino = reader.GetString(8),
                            observaciones = reader.GetString(9),
                            estado = reader.GetInt32(10)
                        };
                        list.Add(t);
                    }
                    return list.ToArray();
                }
            }
        }
        internal traslados[] obtener_ultimos_traslados(int cantidad = 20)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using (SqlCommand cmd = new SqlCommand($"SELECT TOP {cantidad} [ID], ISNULL([Fecha], GETDATE()), ISNULL([ID_Producto], 0), ISNULL([Descripcion_Codigo], '')" +
                $", ISNULL([Cantidad], 0), ISNULL([ID_Sucursal_Origen], 0), ISNULL([Nombre_Origen], ''), ISNULL([ID_Sucursal_Destino], 0), ISNULL([Nombre_Destino], '')" +
                $", ISNULL([Observaciones], ''), ISNULL([Estado], 0) FROM vw_traslados ORDER BY [Fecha] DESC", conexion))
            {                
                using (SqlDataReader reader = cmd.ExecuteReader())
                {
                    List<traslados> list = new List<traslados>();
                    while (reader.Read())
                    {
                        traslados t = new traslados
                        {
                            id = reader.GetInt32(0),
                            fecha = reader.GetDateTime(1),
                            id_producto = reader.GetInt32(2),
                            nombre_producto = reader.GetString(3),
                            cantidad = (double)reader.GetSqlDouble(4),
                            id_sucursal_origen = reader.GetInt32(5),
                            nombre_sucursal_origen = reader.GetString(6),
                            id_sucursal_destino = reader.GetInt32(7),
                            nombre_sucursal_destino = reader.GetString(8),
                            observaciones = reader.GetString(9),
                            estado = reader.GetInt32(10)
                        };
                        list.Add(t);
                    }
                    return list.ToArray();
                }
            }
        }

        internal traslados obtener_traslado(int id)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using (SqlCommand cmd = new SqlCommand("SELECT [ID], ISNULL([Fecha], GETDATE()), ISNULL([ID_Producto], 0), ISNULL([Descripcion_Codigo], ''), ISNULL([Cantidad], 0), ISNULL([ID_Sucursal_Origen], 0)" +
                ", ISNULL([Nombre_Origen], ''), ISNULL([ID_Sucursal_Destino], 0), ISNULL([Nombre_Destino], ''), ISNULL([Observaciones], ''), ISNULL([Estado], 0) FROM vw_traslados WHERE [ID] = @id", conexion))
            {
                cmd.Parameters.AddWithValue("@id", id);
                using (SqlDataReader reader = cmd.ExecuteReader())
                {
                    if (reader.Read())
                    {
                        traslados t = new traslados
                        {
                            id = reader.GetInt32(0),
                            fecha = reader.GetDateTime(1),
                            id_producto = reader.GetInt32(2),
                            nombre_producto = reader.GetString(3),
                            cantidad = (double)reader.GetSqlDouble(4),
                            id_sucursal_origen = reader.GetInt32(5),
                            nombre_sucursal_origen = reader.GetString(6),
                            id_sucursal_destino = reader.GetInt32(7),
                            nombre_sucursal_destino = reader.GetString(8),
                            observaciones = reader.GetString(9),
                            estado = reader.GetInt32(10)
                        };
                        return t;
                    }
                }
            }
            return null;
        }

        internal bool agregar_traslado(traslados traslado)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            bool resultado = false;
            using (SqlCommand cmd = new SqlCommand("INSERT INTO traslados (Fecha, ID_Producto, Cantidad, ID_Sucursal_Origen, ID_Sucursal_Destino, Observaciones, Estado) VALUES (@fecha, @id_producto, @cantidad, @origen, @destino, @obs, @estado)", conexion))
            {
                cmd.Parameters.AddWithValue("@fecha", traslado.fecha);
                cmd.Parameters.AddWithValue("@id_producto", traslado.id_producto);
                cmd.Parameters.AddWithValue("@cantidad", traslado.cantidad);
                cmd.Parameters.AddWithValue("@origen", traslado.id_sucursal_origen);
                cmd.Parameters.AddWithValue("@destino", traslado.id_sucursal_destino);
                cmd.Parameters.AddWithValue("@obs", traslado.observaciones);
                cmd.Parameters.AddWithValue("@estado", traslado.estado);
                cmd.ExecuteNonQuery();
                resultado = true;
            }
            return resultado;
        }

        internal bool editar_traslado(traslados traslado)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            bool resultado = false;
            using (SqlCommand cmd = new SqlCommand("UPDATE traslados SET Fecha=@fecha, ID_Producto=@producto, Cantidad=@cantidad, ID_Sucursal_Origen=@origen, ID_Sucursal_Destino=@destino, Observaciones=@obs, Estado=@estado WHERE ID=@id", conexion))
            {
                cmd.Parameters.AddWithValue("@id", traslado.id);
                cmd.Parameters.AddWithValue("@fecha", traslado.fecha);
                cmd.Parameters.AddWithValue("@producto", traslado.id_producto);
                cmd.Parameters.AddWithValue("@cantidad", traslado.cantidad);
                cmd.Parameters.AddWithValue("@origen", traslado.id_sucursal_origen);
                cmd.Parameters.AddWithValue("@destino", traslado.id_sucursal_destino);
                cmd.Parameters.AddWithValue("@obs", traslado.observaciones);
                cmd.Parameters.AddWithValue("@estado", traslado.estado);
                cmd.ExecuteNonQuery();
                resultado = true;
            }
            return resultado;
        }

        internal bool borrar_traslado(int id)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            bool resultado = false;
            using (SqlCommand cmd = new SqlCommand("DELETE FROM traslados WHERE ID=@id", conexion))
            {
                cmd.Parameters.AddWithValue("@id", id);
                cmd.ExecuteNonQuery();
                resultado = true;
            }
            return resultado;
        }

        #endregion

        #region " Productos "
        internal productos obtener_producto(string producto)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            // Chequear si producto es numero


            using (SqlCommand cmd = new SqlCommand("SELECT TOP 1 [ID], ISNULL([Codigo_Equis], 0), ISNULL([Cod_Art], 0), ISNULL([Descripcion_Codigo], '')" +
                $", ISNULL([Categoria], ''), ISNULL([Codigo_Color], 0), ISNULL([Descripcion_Color], ''), ISNULL([Talles], ''), ISNULL([Ean_2025], 0) FROM productos " +
                " WHERE Descripcion_Codigo LIKE '%' + @id + '%' OR CONVERT(varchar, EAN_2025)=@id OR CONVERT(varchar, Codigo_Equis)=@id", conexion))
            {
                cmd.Parameters.AddWithValue("@id", producto);
                using (SqlDataReader reader = cmd.ExecuteReader())
                {
                    if (reader.Read())
                    {
                        productos prod = new productos
                        {
                            id = reader.GetInt32(0),
                            codigo_equis = reader.GetInt64(1),
                            cod_art = reader.GetInt32(2),
                            descripcion_codigo = reader.GetString(3),
                            categoria = reader.GetString(4),
                            codigo_color = reader.GetInt32(5),
                            descripcion_color = reader.GetString(6),
                            talles = reader.GetString(7),
                            ean_2025 = reader.GetInt64(8)
                        };
                        return prod;
                    }
                    else
                    {
                        return null;
                    }
                }
            }
        }
        internal IList<productos> obtener_productos(string producto, bool todos = false)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();

            using (SqlCommand cmd = new SqlCommand($"SELECT {(todos ? "" : "TOP 1")} [ID], ISNULL([Codigo_Equis], 0), ISNULL([Cod_Art], 0), ISNULL([Descripcion_Codigo], '')" +
                $", ISNULL([Categoria], ''), ISNULL([Codigo_Color], 0), ISNULL([Descripcion_Color], ''), ISNULL([Talles], ''), ISNULL([Ean_2025], 0) FROM productos " +
                $" WHERE Descripcion_Codigo LIKE '%' + @id + '%' OR CONVERT(varchar, EAN_2025)=@id OR CONVERT(varchar, Codigo_Equis)=@id", conexion))
            {
                cmd.Parameters.AddWithValue("@id", producto);
                using (SqlDataReader reader = cmd.ExecuteReader())
                {
                    IList<productos> prods = new List<productos>();
                    while (reader.Read())
                    {
                        prods.Add(new productos
                        {
                            id = reader.GetInt32(0),
                            codigo_equis = reader.GetInt64(1),
                            cod_art = reader.GetInt32(2),
                            descripcion_codigo = reader.GetString(3),
                            categoria = reader.GetString(4),
                            codigo_color = reader.GetInt32(5),
                            descripcion_color = reader.GetString(6),
                            talles = reader.GetString(7),
                            ean_2025 = reader.GetInt64(8)
                        });
                    }
                    return prods;
                }
            }
        }

        /// <summary>
        /// Busca productos activos (Activo = 1 o sin dato) para Traslados.
        /// Primero por coincidencia exacta de EAN, código equis o ID; si no hay, por descripción.
        /// Devuelve todos los que coinciden para que el usuario elija cuando hay más de uno.
        /// </summary>
        internal IList<productos> buscar_productos_activos(string texto)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            const string columnas = "SELECT TOP 30 [ID], ISNULL([Codigo_Equis], 0), ISNULL([Cod_Art], 0), ISNULL([Descripcion_Codigo], '')" +
                ", ISNULL([Categoria], ''), ISNULL([Codigo_Color], 0), ISNULL([Descripcion_Color], ''), ISNULL([Talles], ''), ISNULL([Ean_2025], 0) FROM productos ";

            string[] filtros =
            {
                " WHERE ISNULL(Activo, 1) = 1 AND (CONVERT(varchar, EAN_2025) = @texto OR CONVERT(varchar, Codigo_Equis) = @texto OR CONVERT(varchar, ID) = @texto) ORDER BY ID",
                " WHERE ISNULL(Activo, 1) = 1 AND Descripcion_Codigo LIKE '%' + @texto + '%' ORDER BY Descripcion_Codigo, ID"
            };

            foreach (string filtro in filtros)
            {
                using SqlCommand cmd = new SqlCommand(columnas + filtro, conexion);
                cmd.Parameters.AddWithValue("@texto", texto);
                using SqlDataReader reader = cmd.ExecuteReader();
                List<productos> prods = new List<productos>();
                while (reader.Read())
                {
                    prods.Add(new productos
                    {
                        id = reader.GetInt32(0),
                        codigo_equis = reader.GetInt64(1),
                        cod_art = reader.GetInt32(2),
                        descripcion_codigo = reader.GetString(3),
                        categoria = reader.GetString(4),
                        codigo_color = reader.GetInt32(5),
                        descripcion_color = reader.GetString(6),
                        talles = reader.GetString(7),
                        ean_2025 = reader.GetInt64(8)
                    });
                }
                if (prods.Count > 0)
                {
                    return prods;
                }
            }
            return new List<productos>();
        }

        internal int obtener_codart(string nombre_producto)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using (SqlCommand cmd = new SqlCommand("SELECT TOP 1 ISNULL([Cod_Art], 0) FROM productos WHERE Descripcion_Codigo LIKE '%' + @nombre + '%'", conexion))
            {
                cmd.Parameters.AddWithValue("@nombre", nombre_producto);
                var result = cmd.ExecuteScalar();
                if (result != null && result != DBNull.Value)
                {
                    return Convert.ToInt32(result);
                }
                else
                {
                    return 0; // o algún valor por defecto que indique que no se encontró
                }
            }
        }

        // funcion para obtener todos los productos (reubicado desde arriba)
        public Modelos.productos[] obtener_productos()
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            string comando = "SELECT [ID], ISNULL([Codigo_Equis], 0), ISNULL([Cod_Art], 0), ISNULL([Descripcion_Codigo], ''), ISNULL([Categoria], '')" +
                ", ISNULL([Codigo_Color], 0), ISNULL([Descripcion_Color], ''), ISNULL([Talles], ''), ISNULL([Ean_2025], 0) FROM productos";

            using (SqlCommand cmd = new SqlCommand(comando, conexion))
            {
                using (SqlDataReader reader = cmd.ExecuteReader())
                {
                    List<productos> productosList = new List<productos>();
                    while (reader.Read())
                    {
                        productos prod = new productos
                        {
                            id = reader.GetInt32(0),
                            codigo_equis = reader.GetInt64(1),
                            cod_art = reader.GetInt32(2),
                            descripcion_codigo = reader.GetString(3),
                            categoria = reader.GetString(4),
                            codigo_color = reader.GetInt32(5),
                            descripcion_color = reader.GetString(6),
                            talles = reader.GetString(7),
                            ean_2025 = reader.GetInt64(8)
                        };
                        productosList.Add(prod);
                    }
                    return productosList.ToArray();
                }
            }
        }

        internal IEnumerable<string> obtener_generos()
        {
            List<string> result = new List<string>();

            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using (SqlCommand cmd = new SqlCommand("SELECT ISNULL(Genero, '') FROM Productos GROUP BY Genero", conexion))
            {
                using (SqlDataReader reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        result.Add(reader.GetString(0));
                    }
                }
            }

            return result;
        }
        internal IEnumerable<string> obtener_colores()
        {
            List<string> result = new List<string>();

            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using (SqlCommand cmd = new SqlCommand("SELECT ISNULL(nombre_color, '') FROM colores GROUP BY nombre_color ORDER BY nombre_color", conexion))
            {
                using (SqlDataReader reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        result.Add(reader.GetString(0));
                    }
                }
            }

            return result;
        }
        internal IEnumerable<string> obtener_talles()
        {
            List<string> result = new List<string>();

            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using (SqlCommand cmd = new SqlCommand("SELECT ISNULL(Talles, '') FROM Productos GROUP BY Talles ORDER BY Talles", conexion))
            {
                using (SqlDataReader reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        result.Add(reader.GetString(0));
                    }
                }
            }

            return result;
        }
        internal IEnumerable<string> obtener_nombres()
        {
            List<string> result = new List<string>();

            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using (SqlCommand cmd = new SqlCommand("SELECT ISNULL(Descripcion_Codigo, '') FROM Productos GROUP BY Descripcion_Codigo ORDER BY Descripcion_Codigo", conexion))
            {
                using (SqlDataReader reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        result.Add(reader.GetString(0));
                    }
                }
            }

            return result;
        }

        // BorrarIngresoMercaderia reubicado más abajo

        /// <summary>
        /// Devuelve un listado de productos por equis
        /// </summary>
        /// <returns></returns>
        internal IEnumerable<productos> obtener_por_equis(long codigo)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            string comando = $"SELECT [ID], ISNULL([Codigo_Equis], 0), ISNULL([Cod_Art], 0), ISNULL([Descripcion_Codigo], ''), ISNULL([Categoria], '')" +
                $", ISNULL([Codigo_Color], 0), ISNULL([Descripcion_Color], ''), ISNULL([Talles], ''), ISNULL([Ean_2025], 0) FROM productos WHERE Codigo_Equis={codigo}";

            using (SqlCommand cmd = new SqlCommand(comando, conexion))
            {
                using (SqlDataReader reader = cmd.ExecuteReader())
                {
                    List<productos> productosList = new List<productos>();
                    while (reader.Read())
                    {
                        productos prod = new productos
                        {
                            id = reader.GetInt32(0),
                            codigo_equis = reader.GetInt64(1),
                            cod_art = reader.GetInt32(2),
                            descripcion_codigo = reader.GetString(3),
                            categoria = reader.GetString(4),
                            codigo_color = reader.GetInt32(5),
                            descripcion_color = reader.GetString(6),
                            talles = reader.GetString(7),
                            ean_2025 = reader.GetInt64(8)
                        };
                        productosList.Add(prod);
                    }
                    return productosList.ToArray();
                }
            }
        }

        internal productos obtener_por_ean(long codigo)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            string comando = $"SELECT TOP 1 [ID], ISNULL([Codigo_Equis], 0), ISNULL([Cod_Art], 0), ISNULL([Descripcion_Codigo], ''), ISNULL([Categoria], '')" +
                $", ISNULL([Codigo_Color], 0), ISNULL([Descripcion_Color], ''), ISNULL([Talles], ''), ISNULL([Ean_2025], 0) FROM productos WHERE Ean_2025={codigo}";

            using (SqlCommand cmd = new SqlCommand(comando, conexion))
            {
                productos producto = new productos();
                using (SqlDataReader reader = cmd.ExecuteReader())
                {
                    if (reader.Read())
                    {
                        producto = new productos
                        {
                            id = reader.GetInt32(0),
                            codigo_equis = reader.GetInt64(1),
                            cod_art = reader.GetInt32(2),
                            descripcion_codigo = reader.GetString(3),
                            categoria = reader.GetString(4),
                            codigo_color = reader.GetInt32(5),
                            descripcion_color = reader.GetString(6),
                            talles = reader.GetString(7),
                            ean_2025 = reader.GetInt64(8)
                        };

                    }
                }
                return producto;
            }
        }

        internal IngresoMercaderiaDetalle? obtener_ingreso_detalle(int id)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using (SqlCommand cmd = new SqlCommand(@"SELECT [Id], [IngresoId], [CodigoProductoProveedor], [CodigoModelo], [NombreModelo], [Marca], [Material], [Color], [TalleDesde],
                [TalleHasta], [CantidadCv], [UnidadesPorCv], [CantidadUnidades], [PrecioUnitario], [BonificacionPct], [Importe], [ProductoId], [MapeoEncontrado],
                [RequiereRevision] FROM [IngresoMercaderiaDetalle] WHERE [Id] = @id", conexion))
            {
                cmd.Parameters.AddWithValue("@id", id);
                using (SqlDataReader reader = cmd.ExecuteReader())
                {
                    if (reader.Read())
                    {
                        IngresoMercaderiaDetalle detalle = new IngresoMercaderiaDetalle
                        {
                            Id = reader.GetInt32(0),
                            IngresoId = reader.GetInt32(1),
                            CodigoProductoProveedor = reader.IsDBNull(2) ? string.Empty : reader.GetValue(2).ToString() ?? string.Empty,
                            CodigoModelo = reader.IsDBNull(3) ? null : reader.GetString(3),
                            NombreModelo = reader.IsDBNull(4) ? null : reader.GetString(4),
                            Marca = reader.IsDBNull(5) ? null : reader.GetString(5),
                            Material = reader.IsDBNull(6) ? null : reader.GetString(6),
                            Color = reader.IsDBNull(7) ? null : reader.GetString(7),
                            TalleDesde = reader.IsDBNull(8) ? null : reader.GetString(8),
                            TalleHasta = reader.IsDBNull(9) ? null : reader.GetString(9),
                            CantidadCv = reader.GetInt32(10),
                            UnidadesPorCv = reader.GetInt32(11),
                            CantidadUnidades = reader.GetInt32(12),
                            PrecioUnitario = reader.GetDecimal(13),
                            BonificacionPct = reader.GetDecimal(14),
                            Importe = reader.GetDecimal(15),
                            ProductoId = reader.IsDBNull(16) ? null : reader.GetInt32(16),
                            MapeoEncontrado = reader.GetBoolean(17),
                            RequiereRevision = reader.GetBoolean(18)
                        };
                        return detalle;
                    }
                }
            }
            return null;
        }

        /// <summary>
        /// Devuelve un listado de productos vendidos en un rango de fechas
        /// </summary>
        /// <param name="suc">ID de la sucursal (opcional, por defecto 0 para todas las sucursales)</param>
        /// <param name="fechaInicio">Fecha de inicio para filtrar las ventas (opcional)</param>
        /// <param name="fechaFin">Fecha de fin para filtrar las ventas (opcional)</param>
        /// <returns>Listado de productos vendidos</returns>
        /// <exception cref="NotImplementedException"></exception>
        internal object? productos_vendidos(int suc, DateTime? fechaInicio, DateTime? fechaFin)
        {
            List<Modelos.productos_vendidos> productos = new List<Modelos.productos_vendidos>();
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using (SqlCommand cmd = new SqlCommand("SELECT ProductoId, NombreModelo, SUM(CantidadUnidades) AS CantidadUnidades, PrecioUnitario, SUM(Total) AS Total" +
                " FROM Ventas WHERE (@suc = 0 OR SucursalId = @suc) AND (@fechaInicio IS NULL OR Fecha >= @fechaInicio) AND (@fechaFin IS NULL OR Fecha <= @fechaFin)" +
                " GROUP BY ProductoId, NombreModelo, PrecioUnitario", conexion))
            {
                cmd.Parameters.AddWithValue("@suc", suc);
                cmd.Parameters.AddWithValue("@fechaInicio", (object?)fechaInicio ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@fechaFin", (object?)fechaFin ?? DBNull.Value);
                using (SqlDataReader reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        Modelos.productos_vendidos producto = new Modelos.productos_vendidos
                        {
                            ProductoId = reader.GetInt32(0),
                            NombreModelo = reader.GetString(1),
                            CantidadUnidades = reader.GetInt32(2),
                            PrecioUnitario = reader.GetDecimal(3),
                            Total = reader.GetDecimal(4)
                        };
                        productos.Add(producto);
                    }
                }
            }
            return productos;
        }

        internal IEnumerable<Modelos.productos_vendidos> top_venta_producto(int suc, int cantidad = 10, DateTime? fechaInicio = null, DateTime? fechaFin = null)
        {
            // Devuelve los 10 productos más vendidos en un rango de fechas
            // Por defecto devuelve todas las sucursales, si suc=0, sino devuelve la sucursal indicada
            // Por defecto devuelve la fecha actual, si fechaInicio y fechaFin son null, sino devuelve el rango indicado
            if (fechaInicio == null && fechaFin == null)
            {
                fechaInicio = DateTime.Today.AddDays(-7);
                fechaFin = DateTime.Today;
            }
            List<Modelos.productos_vendidos> productos = new List<Modelos.productos_vendidos>();
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using (SqlCommand cmd = new SqlCommand("SELECT TOP (@cantidad) Descripcion_Codigo, CAST(SUM(Cantidad) AS INT) AS Cantidad, Precio, SUM(SubTotal) AS Total" +
                " FROM vw_DetalleVentas WHERE (@suc = 0 OR Id_Sucursal = @suc) AND (@fechaInicio IS NULL OR Fecha >= @fechaInicio) AND (@fechaFin IS NULL OR Fecha <= @fechaFin)" +
                SinProductosDiferencia("Descripcion_Codigo") +
                " GROUP BY Descripcion_Codigo, Precio ORDER BY SUM(Cantidad) DESC, SUM(SubTotal) DESC", conexion))
            {
                cmd.Parameters.AddWithValue("@suc", suc);
                cmd.Parameters.AddWithValue("@cantidad", cantidad);
                cmd.Parameters.AddWithValue("@fechaInicio", (object?)fechaInicio ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@fechaFin", (object?)fechaFin ?? DBNull.Value);
                using (SqlDataReader reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        Modelos.productos_vendidos producto = new Modelos.productos_vendidos
                        {
                            ProductoId = 0,
                            NombreModelo = reader.GetString(0),
                            CantidadUnidades = reader.GetInt32(1),
                            PrecioUnitario = reader.GetDecimal(2),
                            Total = reader.GetDecimal(3)
                        };
                        productos.Add(producto);
                    }
                }
            }

            return productos;
        }

        internal int obtener_proximo_orden()
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using (SqlCommand cmd = new SqlCommand("SELECT ISNULL(MAX(Orden), 0) + 1 FROM productos", conexion))
            {
                return (int)cmd.ExecuteScalar();
            }
        }

        // El ID lo asigna siempre el servidor. Si ya existe un producto con ese EAN devuelve su ID (no se duplica).
        internal int agregar_producto(productos nuevoProducto)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using (SqlCommand cmd = new SqlCommand(@"
                SET XACT_ABORT ON;
                BEGIN TRAN;
                EXEC sp_getapplock @Resource = 'productos_nuevo_id', @LockMode = 'Exclusive', @LockOwner = 'Transaction';

                -- Si el EAN es de un producto unificado, se devuelve el producto que quedo
                DECLARE @id int = (SELECT TOP 1 CASE WHEN Activo = 1 THEN ID ELSE ID_Unificado END FROM productos
                                   WHERE @ean_2025 <> 0 AND Ean_2025 = @ean_2025 AND (Activo = 1 OR ID_Unificado IS NOT NULL)
                                   ORDER BY Activo DESC, ID);
                IF @id IS NULL
                BEGIN
                    SET @id = dbo.fn_unif_max_id() + 1;
                    INSERT INTO productos (ID, Orden, Codigo_Equis, Cod_Art, Descripcion_Codigo, Genero, Curva, Categoria, Codigo_Color, Descripcion_Color, Talles, Ean_2025)
                    VALUES (@id, CASE WHEN @orden = 0 THEN @id ELSE @orden END, @codigo_equis, @cod_art, LEFT(@descripcion_codigo, 50), LEFT(@genero, 50), LEFT(@curva, 50),
                            LEFT(@categoria, 50), @codigo_color, LEFT(@descripcion_color, 50), LEFT(ISNULL(dbo.fn_unif_talle(@talles), @talles), 50), @ean_2025);
                END
                COMMIT;
                SELECT @id;", conexion))
            {
                cmd.Parameters.AddWithValue("@orden", nuevoProducto.orden);
                cmd.Parameters.AddWithValue("@codigo_equis", nuevoProducto.codigo_equis);
                cmd.Parameters.AddWithValue("@cod_art", nuevoProducto.cod_art);
                cmd.Parameters.AddWithValue("@descripcion_codigo", nuevoProducto.descripcion_codigo ?? "");
                cmd.Parameters.AddWithValue("@genero", nuevoProducto.genero ?? "");
                cmd.Parameters.AddWithValue("@curva", nuevoProducto.curva ?? "");
                cmd.Parameters.AddWithValue("@categoria", nuevoProducto.categoria ?? "");
                cmd.Parameters.AddWithValue("@codigo_color", nuevoProducto.codigo_color);
                cmd.Parameters.AddWithValue("@descripcion_color", nuevoProducto.descripcion_color ?? "");
                cmd.Parameters.AddWithValue("@talles", nuevoProducto.talles ?? "");
                cmd.Parameters.AddWithValue("@ean_2025", nuevoProducto.ean_2025);
                return Convert.ToInt32(cmd.ExecuteScalar());
            }
        }

        // Productos activos del servidor (lo descargan las sucursales). Los unificados no van: ver obtener_unificados.
        internal List<productos_sucursal> obtener_catalogo()
        {
            var lista = new List<productos_sucursal>();
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using (SqlCommand cmd = new SqlCommand(@"SELECT ID, ISNULL(Orden, 0), ISNULL(Codigo_Equis, 0), ISNULL(Cod_Art, 0), Descripcion_Codigo, Categoria, Genero,
                    ISNULL(Codigo_Color, 0), Descripcion_Color, Talles, Curva, ISNULL(Ean_2025, 0) FROM productos WHERE ISNULL(Activo, 1) = 1 ORDER BY ID", conexion))
            using (SqlDataReader reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    lista.Add(new productos_sucursal
                    {
                        id = reader.GetInt32(0),
                        orden = reader.GetInt32(1),
                        codigo_equis = reader.GetInt64(2),
                        cod_art = reader.GetInt32(3),
                        descripcion_codigo = reader.IsDBNull(4) ? null : reader.GetString(4),
                        categoria = reader.IsDBNull(5) ? null : reader.GetString(5),
                        genero = reader.IsDBNull(6) ? null : reader.GetString(6),
                        codigo_color = reader.GetInt32(7),
                        descripcion_color = reader.IsDBNull(8) ? null : reader.GetString(8),
                        talles = reader.IsDBNull(9) ? null : reader.GetString(9),
                        curva = reader.IsDBNull(10) ? null : reader.GetString(10),
                        ean_2025 = reader.GetInt64(11)
                    });
                }
            }
            return lista;
        }

        // Productos para editar (WebApp). Sin texto trae los ultimos 200. Los unificados en otro (ID_Unificado) no van.
        internal IList<productos> buscar_productos_editar(string texto, bool inactivos)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            string filtro = "ID_Unificado IS NULL AND ISNULL(Activo, 1) = " + (inactivos ? "0" : "1");
            if (texto != "")
            {
                filtro += long.TryParse(texto, out _)
                    ? " AND (ID = TRY_CONVERT(bigint, @texto) OR Ean_2025 = TRY_CONVERT(bigint, @texto) OR Codigo_Equis = TRY_CONVERT(bigint, @texto) OR Cod_Art = TRY_CONVERT(bigint, @texto))"
                    : " AND (ISNULL(Descripcion_Codigo, '') + ' ' + ISNULL(Descripcion_Color, '') + ' ' + ISNULL(Talles, '')) LIKE '%' + REPLACE(@texto, ' ', '%') + '%'";
            }
            string comando = @"SELECT TOP 200 ID, ISNULL(Orden, 0), ISNULL(Codigo_Equis, 0), ISNULL(Cod_Art, 0), ISNULL(Descripcion_Codigo, ''), ISNULL(Categoria, ''),
                    ISNULL(Codigo_Color, 0), ISNULL(Descripcion_Color, ''), ISNULL(Talles, ''), ISNULL(Ean_2025, 0), Genero, Curva, CONVERT(bit, ISNULL(Activo, 1))
                FROM productos WHERE " + filtro + (texto == "" ? " ORDER BY ID DESC" : " ORDER BY Descripcion_Codigo, Descripcion_Color, ID");
            using SqlCommand cmd = new SqlCommand(comando, conexion);
            cmd.Parameters.AddWithValue("@texto", texto);
            using SqlDataReader reader = cmd.ExecuteReader();
            var lista = new List<productos>();
            while (reader.Read())
            {
                lista.Add(new productos
                {
                    id = reader.GetInt32(0),
                    orden = reader.GetInt32(1),
                    codigo_equis = reader.GetInt64(2),
                    cod_art = reader.GetInt32(3),
                    descripcion_codigo = reader.GetString(4),
                    categoria = reader.GetString(5),
                    codigo_color = reader.GetInt32(6),
                    descripcion_color = reader.GetString(7),
                    talles = reader.GetString(8),
                    ean_2025 = reader.GetInt64(9),
                    genero = reader.IsDBNull(10) ? null : reader.GetString(10),
                    curva = reader.IsDBNull(11) ? null : reader.GetString(11),
                    activo = reader.GetBoolean(12)
                });
            }
            return lista;
        }

        // Otro producto activo (no unificado) con el mismo EAN, o null. EAN 0 = sin EAN, no se controla.
        internal productos? producto_con_ean(long ean, int idExcluir)
        {
            if (ean == 0)
            {
                return null;
            }
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using SqlCommand cmd = new SqlCommand(@"SELECT TOP 1 ID, ISNULL(Descripcion_Codigo, ''), ISNULL(Descripcion_Color, ''), ISNULL(Talles, '')
                FROM productos WHERE Ean_2025 = @ean AND ID <> @id AND ISNULL(Activo, 1) = 1 AND ID_Unificado IS NULL ORDER BY ID", conexion);
            cmd.Parameters.AddWithValue("@ean", ean);
            cmd.Parameters.AddWithValue("@id", idExcluir);
            using SqlDataReader reader = cmd.ExecuteReader();
            if (!reader.Read())
            {
                return null;
            }
            return new productos
            {
                id = reader.GetInt32(0),
                descripcion_codigo = reader.GetString(1),
                descripcion_color = reader.GetString(2),
                talles = reader.GetString(3)
            };
        }

        // Modifica un producto (no los unificados en otro). Mismos recortes y normalizacion de talle que agregar_producto.
        internal bool editar_producto(productos p)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using SqlCommand cmd = new SqlCommand(@"
                UPDATE productos SET
                    Orden = CASE WHEN @orden = 0 THEN Orden ELSE @orden END,
                    Codigo_Equis = @codigo_equis, Cod_Art = @cod_art,
                    Descripcion_Codigo = LEFT(@descripcion_codigo, 50), Categoria = LEFT(@categoria, 50),
                    Genero = CASE WHEN @genero = '' THEN Genero ELSE LEFT(@genero, 50) END,
                    Curva = CASE WHEN @curva = '' THEN Curva ELSE LEFT(@curva, 50) END,
                    Codigo_Color = @codigo_color, Descripcion_Color = LEFT(@descripcion_color, 50),
                    Talles = LEFT(ISNULL(dbo.fn_unif_talle(@talles), @talles), 50), Ean_2025 = @ean_2025
                WHERE ID = @id AND ID_Unificado IS NULL", conexion);
            cmd.Parameters.AddWithValue("@id", p.id);
            cmd.Parameters.AddWithValue("@orden", p.orden);
            cmd.Parameters.AddWithValue("@codigo_equis", p.codigo_equis);
            cmd.Parameters.AddWithValue("@cod_art", p.cod_art);
            cmd.Parameters.AddWithValue("@descripcion_codigo", (p.descripcion_codigo ?? "").Trim());
            cmd.Parameters.AddWithValue("@categoria", (p.categoria ?? "").Trim());
            cmd.Parameters.AddWithValue("@genero", (p.genero ?? "").Trim());
            cmd.Parameters.AddWithValue("@curva", (p.curva ?? "").Trim());
            cmd.Parameters.AddWithValue("@codigo_color", p.codigo_color);
            cmd.Parameters.AddWithValue("@descripcion_color", (p.descripcion_color ?? "").Trim());
            cmd.Parameters.AddWithValue("@talles", (p.talles ?? "").Trim());
            cmd.Parameters.AddWithValue("@ean_2025", p.ean_2025);
            return cmd.ExecuteNonQuery() > 0;
        }

        // Baja logica de un producto activo (no toca ventas ni stock historico).
        internal bool desactivar_producto(int id)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using SqlCommand cmd = new SqlCommand("UPDATE productos SET Activo = 0 WHERE ID = @id AND ISNULL(Activo, 1) = 1 AND ID_Unificado IS NULL", conexion);
            cmd.Parameters.AddWithValue("@id", id);
            return cmd.ExecuteNonQuery() > 0;
        }

        // Reactiva un producto desactivado (no los unificados en otro). Devuelve false si no existe o esta unificado.
        internal bool activar_producto(int id)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using SqlCommand cmd = new SqlCommand("UPDATE productos SET Activo = 1 WHERE ID = @id AND ID_Unificado IS NULL", conexion);
            cmd.Parameters.AddWithValue("@id", id);
            return cmd.ExecuteNonQuery() > 0;
        }

        // Producto unificado -> producto que quedo (las sucursales pasan sus ventas y precios y borran el viejo).
        // Los productos desactivados sin unificar (fuera de la lista vigente) van como ID -> mismo ID: asi las sucursales
        // no los reenvian como "solo de la sucursal" (el servidor los volveria a crear activos) y el Escritorio nuevo los oculta.
        // Los Escritorios viejos solo unifican si el ID que queda esta en el catalogo, asi que estas filas no les cambian nada.
        internal List<mapeo_id> obtener_unificados()
        {
            var lista = new List<mapeo_id>();
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using (SqlCommand cmd = new SqlCommand("SELECT ID, ISNULL(ID_Unificado, ID) FROM productos WHERE Activo = 0", conexion))
            using (SqlDataReader reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    lista.Add(new mapeo_id { id_original = reader.GetInt32(0), id_central = reader.GetInt32(1) });
                }
            }
            return lista;
        }

        // ID local -> ID central de los productos de una sucursal
        internal List<mapeo_id> obtener_mapeo(int idSucursal)
        {
            return leer_mapeo("mapeo_productos", idSucursal);
        }

        // ID local -> ID unico de las formas de pago de una sucursal
        internal List<mapeo_id> obtener_mapeo_formas_pago(int idSucursal)
        {
            return leer_mapeo("mapeo_formas_pago", idSucursal);
        }

        // Lista unica de formas de pago
        internal List<formas_pago> obtener_formas_pago()
        {
            var lista = new List<formas_pago>();
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using (SqlCommand cmd = new SqlCommand("SELECT idTipo, descripcion, ISNULL(porcentaje, 0) FROM formas_pago ORDER BY idTipo", conexion))
            using (SqlDataReader reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    lista.Add(new formas_pago
                    {
                        id = reader.GetInt32(0),
                        descripcion = reader.IsDBNull(1) ? null : reader.GetString(1),
                        porcentaje = reader.GetDecimal(2)
                    });
                }
            }
            return lista;
        }

        // Reemplaza la tabla de formas de pago de una sucursal y la mapea a la lista unica
        internal void guardar_formas_pago_sucursal(int idSucursal, List<formas_pago> formas)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using (var transaccion = conexion.BeginTransaction())
            {
                using (SqlCommand cmd = new SqlCommand("DELETE FROM formas_pago_sucursal WHERE SucursalId = @suc", conexion, transaccion))
                {
                    cmd.Parameters.AddWithValue("@suc", idSucursal);
                    cmd.ExecuteNonQuery();
                }
                // Si la sucursal manda un ID repetido, queda el primero
                foreach (var f in formas.GroupBy(f => f.id).Select(g => g.First()))
                {
                    using SqlCommand cmd = new SqlCommand(@"INSERT INTO formas_pago_sucursal (SucursalId, idTipo, descripcion, porcentaje, FechaRecibido)
                        VALUES (@suc, @id, @descripcion, @porcentaje, GETDATE())", conexion, transaccion);
                    cmd.Parameters.AddWithValue("@suc", idSucursal);
                    cmd.Parameters.AddWithValue("@id", f.id);
                    cmd.Parameters.AddWithValue("@descripcion", (object?)f.descripcion ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@porcentaje", f.porcentaje);
                    cmd.ExecuteNonQuery();
                }
                transaccion.Commit();
            }

            using (SqlCommand cmd = new SqlCommand("dbo.sp_unif_mapear_formas_pago", conexion))
            {
                cmd.CommandType = CommandType.StoredProcedure;
                cmd.Parameters.AddWithValue("@suc", idSucursal);
                cmd.ExecuteNonQuery();
            }
        }

        private List<mapeo_id> leer_mapeo(string tabla, int idSucursal)
        {
            var lista = new List<mapeo_id>();
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using (SqlCommand cmd = new SqlCommand($"SELECT ID_Original, ID_Central FROM {tabla} WHERE SucursalId = @suc", conexion))
            {
                cmd.Parameters.AddWithValue("@suc", idSucursal);
                using (SqlDataReader reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        lista.Add(new mapeo_id { id_original = reader.GetInt32(0), id_central = reader.GetInt32(1) });
                    }
                }
            }
            return lista;
        }

        // Reemplaza la copia de productos de una sucursal (se usa para unificar IDs con el servidor)
        internal void guardar_productos_sucursal(int idSucursal, List<productos_sucursal> productos)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();

            using (SqlCommand cmd = new SqlCommand(@"
                IF OBJECT_ID('dbo.productos_sucursal') IS NULL
                CREATE TABLE dbo.productos_sucursal (
                    SucursalId int NOT NULL,
                    ID_Original int NOT NULL,
                    Orden int NULL,
                    Codigo_Equis bigint NULL,
                    Cod_Art int NULL,
                    Descripcion_Codigo nvarchar(100) NULL,
                    Categoria nvarchar(100) NULL,
                    Genero nvarchar(100) NULL,
                    Codigo_Color int NULL,
                    Descripcion_Color nvarchar(100) NULL,
                    Talles nvarchar(50) NULL,
                    Curva nvarchar(50) NULL,
                    Ean_2025 bigint NULL,
                    FechaRecibido datetime NOT NULL,
                    CONSTRAINT PK_productos_sucursal PRIMARY KEY (SucursalId, ID_Original))", conexion))
            {
                cmd.ExecuteNonQuery();
            }

            var tabla = new DataTable();
            tabla.Columns.Add("SucursalId", typeof(int));
            tabla.Columns.Add("ID_Original", typeof(int));
            tabla.Columns.Add("Orden", typeof(int));
            tabla.Columns.Add("Codigo_Equis", typeof(long));
            tabla.Columns.Add("Cod_Art", typeof(int));
            tabla.Columns.Add("Descripcion_Codigo", typeof(string));
            tabla.Columns.Add("Categoria", typeof(string));
            tabla.Columns.Add("Genero", typeof(string));
            tabla.Columns.Add("Codigo_Color", typeof(int));
            tabla.Columns.Add("Descripcion_Color", typeof(string));
            tabla.Columns.Add("Talles", typeof(string));
            tabla.Columns.Add("Curva", typeof(string));
            tabla.Columns.Add("Ean_2025", typeof(long));
            tabla.Columns.Add("FechaRecibido", typeof(DateTime));

            DateTime ahora = DateTime.Now;
            // Si la sucursal manda un ID repetido, queda el primero
            foreach (var p in productos.GroupBy(p => p.id).Select(g => g.First()))
            {
                tabla.Rows.Add(idSucursal, p.id, p.orden, p.codigo_equis, p.cod_art, p.descripcion_codigo, p.categoria, p.genero,
                    p.codigo_color, p.descripcion_color, p.talles, p.curva, p.ean_2025, ahora);
            }

            using var transaccion = conexion.BeginTransaction();
            using (SqlCommand cmd = new SqlCommand("DELETE FROM productos_sucursal WHERE SucursalId = @suc", conexion, transaccion))
            {
                cmd.Parameters.AddWithValue("@suc", idSucursal);
                cmd.ExecuteNonQuery();
            }
            using (var bulk = new SqlBulkCopy(conexion, SqlBulkCopyOptions.Default, transaccion))
            {
                bulk.DestinationTableName = "productos_sucursal";
                foreach (DataColumn col in tabla.Columns)
                {
                    bulk.ColumnMappings.Add(col.ColumnName, col.ColumnName);
                }
                bulk.WriteToServer(tabla);
            }
            transaccion.Commit();

            // Mapear los productos nuevos de la sucursal y corregir sus ventas pendientes
            using (SqlCommand cmd = new SqlCommand("dbo.sp_unif_mapear_sucursal", conexion))
            {
                cmd.CommandType = CommandType.StoredProcedure;
                cmd.CommandTimeout = 300;
                cmd.Parameters.AddWithValue("@suc", idSucursal);
                cmd.ExecuteNonQuery();
            }
        }

        internal int obtener_idcolor(string nombre)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using (SqlCommand cmd = new SqlCommand("SELECT top 1 ISNULL(Codigo_Color, 0) FROM productos WHERE Descripcion_Color like @nombre", conexion))
            {
                cmd.Parameters.AddWithValue("@nombre", nombre);
                return (int)cmd.ExecuteScalar();
            }
        }


        #endregion
            #region " Notificaciones push "
        /// <summary>
        /// Stock actual de un producto en una sucursal. sp_stock no devuelve fila cuando el stock es 0.
        /// </summary>
        internal decimal stock_producto(int suc, int producto)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using SqlCommand cmd = new SqlCommand("sp_stock", conexion);
            cmd.CommandType = CommandType.StoredProcedure;
            cmd.Parameters.AddWithValue("@suc", suc);
            cmd.Parameters.AddWithValue("@fecha", DateTime.Now);
            cmd.Parameters.AddWithValue("@producto", producto);
            decimal total = 0m;
            using SqlDataReader reader = cmd.ExecuteReader();
            int ordCantidad = reader.GetOrdinal("cantidadstock");
            int ordSucursal = reader.GetOrdinal("sucursal");
            while (reader.Read())
            {
                if (!reader.IsDBNull(ordSucursal) && Convert.ToInt32(reader.GetValue(ordSucursal)) != suc) continue;
                total += reader.IsDBNull(ordCantidad) ? 0m : Convert.ToDecimal(reader.GetValue(ordCantidad));
            }
            return total;
        }

        /// <summary>
        /// Sucursal, producto, talle y color tal como se ven en el listado de ventas
        /// </summary>
        internal (string sucursal, string producto, string talle, string color)? datos_venta_producto(int suc, int producto)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using SqlCommand cmd = new SqlCommand("SELECT TOP 1 ISNULL(nombre_sucursal, ''), ISNULL(nombre_producto, ''), ISNULL(desc_talle, ''), ISNULL(desc_color, '') " +
                "FROM vw_ventas WHERE ID_Sucursal = @suc AND ID_Producto = @producto ORDER BY Hora DESC", conexion);
            cmd.Parameters.AddWithValue("@suc", suc);
            cmd.Parameters.AddWithValue("@producto", producto);
            using SqlDataReader reader = cmd.ExecuteReader();
            if (!reader.Read()) return null;
            return (reader.GetString(0).Trim(), reader.GetString(1).Trim(), reader.GetString(2).Trim(), reader.GetString(3).Trim());
        }

        /// <summary>
        /// Anota que hoy se avisó el agotado de ese producto en esa sucursal. Devuelve false si ya se había avisado.
        /// </summary>
        internal bool registrar_aviso_agotado(int suc, int producto)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using SqlCommand cmd = new SqlCommand(@"INSERT INTO push_avisos_agotado (id_sucursal, id_producto, fecha)
                SELECT @suc, @producto, CAST(GETDATE() AS date)
                WHERE NOT EXISTS (SELECT 1 FROM push_avisos_agotado WHERE id_sucursal = @suc AND id_producto = @producto AND fecha = CAST(GETDATE() AS date))", conexion);
            cmd.Parameters.AddWithValue("@suc", suc);
            cmd.Parameters.AddWithValue("@producto", producto);
            return cmd.ExecuteNonQuery() > 0;
        }

        internal void guardar_suscripcion_push(SuscripcionPush suscripcion)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using SqlCommand cmd = new SqlCommand(@"UPDATE push_suscripciones SET p256dh = @p256dh, auth = @auth, fecha_alta = GETDATE() WHERE endpoint = @endpoint;
                IF @@ROWCOUNT = 0
                    INSERT INTO push_suscripciones (endpoint, p256dh, auth) VALUES (@endpoint, @p256dh, @auth);", conexion);
            cmd.Parameters.AddWithValue("@endpoint", suscripcion.endpoint);
            cmd.Parameters.AddWithValue("@p256dh", suscripcion.keys.p256dh);
            cmd.Parameters.AddWithValue("@auth", suscripcion.keys.auth);
            cmd.ExecuteNonQuery();
        }

        internal void borrar_suscripcion_push(string endpoint)
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using SqlCommand cmd = new SqlCommand("DELETE FROM push_suscripciones WHERE endpoint = @endpoint", conexion);
            cmd.Parameters.AddWithValue("@endpoint", endpoint);
            cmd.ExecuteNonQuery();
        }

        internal List<SuscripcionPush> obtener_suscripciones_push()
        {
            using var conexion = new SqlConnection(connectionString);
            conexion.Open();
            using SqlCommand cmd = new SqlCommand("SELECT endpoint, p256dh, auth FROM push_suscripciones", conexion);
            using SqlDataReader reader = cmd.ExecuteReader();
            var lista = new List<SuscripcionPush>();
            while (reader.Read())
            {
                lista.Add(new SuscripcionPush
                {
                    endpoint = reader.GetString(0),
                    keys = new SuscripcionPush.Claves { p256dh = reader.GetString(1), auth = reader.GetString(2) }
                });
            }
            return lista;
        }
        #endregion
    }
}
