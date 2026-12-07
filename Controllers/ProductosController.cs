using Microsoft.AspNetCore.Mvc;
using System.Linq;
using Havaianas_Api.Modelos;
using Havaianas_Api.Datos;
using Microsoft.AspNetCore.Authorization;

namespace Havaianas_Api.Controllers
{
    [ApiController]
    [Route("[controller]")]
    public class ProductosController : ControllerBase
    {
        private readonly sql_db sql = new sql_db();

        [HttpGet]
        public ActionResult<IEnumerable<productos>> Get()
        {
            productos[] productos = sql.obtener_productos();
            return Ok(productos);
        }
        [HttpGet("{nombre}")]
        public ActionResult<productos> Get(string nombre)
        {
            productos producto = sql.obtener_producto(nombre);
            
            if (producto == null)
            {
                return NotFound();
            }
            return Ok(producto);
        }       
        [HttpGet("Busqueda")]
        public ActionResult<IList<productos>> GetBusqueda(string nombre, bool todos = false)
        {
            IList<productos> productos = sql.obtener_productos(nombre, todos);
            
            if (productos == null || !productos.Any())
            {
                return NotFound();
            }
            return Ok(productos);
        }       
        // Productos activos que coinciden con EAN / código equis / ID (o descripción). Usado en Traslados.
        [HttpGet("Activos")]
        public ActionResult<IList<productos>> GetActivos(string texto)
        {
            if (string.IsNullOrWhiteSpace(texto))
            {
                return BadRequest();
            }
            IList<productos> productos = sql.buscar_productos_activos(texto.Trim());
            if (!productos.Any())
            {
                return NotFound();
            }
            return Ok(productos);
        }
        [HttpGet("codart")]
        public ActionResult<long> GetCodArt(string nombre)
        {
            long producto = sql.obtener_codart(nombre);
            
            if (producto == 0)
            {
                return NotFound();
            }
            return Ok(producto);
        }
        [HttpGet("idcolor")]
        public ActionResult<int> GetIdColor(string nombre)
        {
            int producto = sql.obtener_idcolor(nombre);

            if (producto == 0)
            {
                return NotFound();
            }
            return Ok(producto);
        }
        [HttpPost]
        public ActionResult<productos> Post([FromBody] productos nuevoProducto)
        {
            int nid = sql.agregar_producto(nuevoProducto);
            return Ok(nid);
        }

        // Búsqueda para la pantalla de edición de productos de la WebApp: por ID / EAN / código equis / cod. art. exactos
        // o por descripción. Con inactivos = true trae solo los desactivados (los unificados en otro no se muestran).
        [HttpGet("Editar")]
        public ActionResult<IList<productos>> GetEditar(string? texto, bool inactivos = false)
        {
            return Ok(sql.buscar_productos_editar((texto ?? "").Trim(), inactivos));
        }

        // Modifica los datos de un producto del catálogo central. Las sucursales lo reciben al bajar el catálogo
        // (cada 2 h o con Actualizar). 409 si otro producto activo ya tiene ese EAN.
        [HttpPut("{id:int}")]
        public ActionResult Put(int id, [FromBody] productos producto)
        {
            if (producto == null || string.IsNullOrWhiteSpace(producto.descripcion_codigo))
            {
                return BadRequest(new { message = "Falta la descripción del producto." });
            }
            producto.id = id;
            productos? duplicado = sql.producto_con_ean(producto.ean_2025, id);
            if (duplicado != null)
            {
                return Conflict(new { message = $"El EAN {producto.ean_2025} ya es del producto {duplicado.id}: {duplicado.descripcion_codigo} {duplicado.descripcion_color} {duplicado.talles}", producto = duplicado });
            }
            if (!sql.editar_producto(producto))
            {
                return NotFound(new { message = "El producto no existe o está unificado en otro." });
            }
            return Ok(new { message = "Producto guardado." });
        }

        // Baja lógica (Activo = 0): se conservan ventas, ingresos y traslados. Las sucursales lo dejan de mostrar
        // y se puede volver a activar con POST Productos/{id}/Activar.
        [HttpDelete("{id:int}")]
        public ActionResult Delete(int id)
        {
            if (!sql.desactivar_producto(id))
            {
                return NotFound(new { message = "El producto no existe o ya estaba desactivado." });
            }
            return Ok(new { message = "Producto desactivado." });
        }

        // Recibe todos los productos de la base local de una sucursal (para unificar IDs)
        [HttpPost("Sucursal/{idSucursal}")]
        [RequestSizeLimit(50_000_000)]
        public ActionResult PostProductosSucursal(int idSucursal, [FromBody] List<productos_sucursal> productos)
        {
            if (idSucursal <= 0 || productos == null || productos.Count == 0)
            {
                return BadRequest("No se recibieron productos.");
            }
            try
            {
                sql.guardar_productos_sucursal(idSucursal, productos);
                return Ok(productos.Count);
            }
            catch (Exception ex)
            {
                return StatusCode(500, $"Error al guardar productos: {ex.Message}");
            }
        }

        // Vuelve a activar un producto desactivado (fuera de la lista vigente). Lo usa el Escritorio (Productos > Ver desactivados).
        // Los unificados en otro (con ID_Unificado) no se reactivan.
        [HttpPost("{id:int}/Activar")]
        public ActionResult PostActivar(int id)
        {
            if (!sql.activar_producto(id))
            {
                return NotFound("El producto no existe o está unificado en otro.");
            }
            return Ok();
        }

        // Productos activos del servidor (lo descargan las sucursales)
        [HttpGet("Catalogo")]
        public ActionResult<IEnumerable<productos_sucursal>> GetCatalogo()
        {
            return Ok(sql.obtener_catalogo());
        }

        // Productos unificados: ID viejo -> ID del producto que quedo
        [HttpGet("Unificados")]
        public ActionResult<IEnumerable<mapeo_id>> GetUnificados()
        {
            return Ok(sql.obtener_unificados());
        }

        // ID local -> ID central de los productos de una sucursal
        [HttpGet("Mapeo/{idSucursal}")]
        public ActionResult<IEnumerable<mapeo_id>> GetMapeo(int idSucursal)
        {
            return Ok(sql.obtener_mapeo(idSucursal));
        }

        // Obtener el proximo orden
        [HttpGet("ProximoOrden")]
        public ActionResult<int> GetProximoOrden()
        {
            int proximoOrden = sql.obtener_proximo_orden();
            return Ok(proximoOrden);
        }

        // Obtener listado de Generos
        [HttpGet("Generos")]
        public IEnumerable<string> GetGeneros()
        {
            return sql.obtener_generos();
        }
        // Obtener listado de colores
        [HttpGet("Colores")]
        public IEnumerable<string> GetColores()
        {
            return sql.obtener_colores();
        }
        // Obtener listado de talles
        [HttpGet("Talles")]
        public IEnumerable<string> GetTalles()
        {
            return sql.obtener_talles();
        }
        
        // Obtener listado de nombres
        [HttpGet("Nombres")]
        public IEnumerable<string> GetNombres()
        {
            return sql.obtener_nombres();
        }

        // Obtener listado de productos por codigo equis
        [HttpGet("PorCodigoEquis/{codigo}")]
        public ActionResult<IEnumerable<productos>> GetProductos(long codigo)
        {
            var productos = sql.obtener_por_equis(codigo);
            if (productos == null || !productos.Any())
            {
                return NotFound();
            }
            return Ok(productos);
        }

        // Obtener producto por ean
        [HttpGet("PorEan/{codigo}")]
        public ActionResult<productos> GetProductoEan(long codigo)
        {
            var producto = sql.obtener_por_ean(codigo);
            if (producto == null )
            {
                return NotFound();
            }
            return Ok(producto);
        }
    }    
}