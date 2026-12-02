using Microsoft.AspNetCore.Mvc;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Havaianas_Api.Controllers
{
    /// <summary>
    /// Actualizaciones automáticas de Havaianas Escritorio.
    ///
    /// Los paquetes NO están en la base: son archivos en la carpeta "Actualizaciones:Carpeta"
    /// (por defecto App_Data\actualizaciones junto al .dll). El script Publicar-Version.ps1 del repo
    /// Havaianas-Escritorio deja ahí el zip de la versión y escribe "escritorio.json" con
    /// { version, archivo, sha256, tamanio, obligatoria, notas, fecha }.
    ///
    /// Cada local (con su X-Clave-Sucursal) pregunta la última versión, baja el zip y avisa qué
    /// versión quedó instalada. Lo instalado se guarda en "instaladas.json" en la misma carpeta.
    /// </summary>
    [ApiController]
    [Route("[controller]")]
    public class ActualizacionesController : ControllerBase
    {
        private const string Manifiesto = "escritorio.json";
        private const string Instaladas = "instaladas.json";
        private static readonly object bloqueo = new object();
        private static readonly Regex nombreZipValido = new Regex(@"^[A-Za-z0-9._-]+\.zip$");
        private static readonly JsonSerializerOptions opcionesJson = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = true
        };

        private readonly string carpeta;

        public ActualizacionesController(IConfiguration config, IWebHostEnvironment env)
        {
            var configurada = config["Actualizaciones:Carpeta"];
            carpeta = string.IsNullOrWhiteSpace(configurada)
                ? Path.Combine(env.ContentRootPath, "App_Data", "actualizaciones")
                : configurada;
        }

        public class VersionEscritorio
        {
            public string version { get; set; } = "";
            public string archivo { get; set; } = "";
            public string sha256 { get; set; } = "";
            public long tamanio { get; set; }
            public bool obligatoria { get; set; }
            public string notas { get; set; } = "";
            public string fecha { get; set; } = "";
        }

        public class VersionInstalada
        {
            public string sucursal { get; set; } = "";
            public string equipo { get; set; } = "";
            public string version { get; set; } = "";
            public string fecha { get; set; } = "";
        }

        public class AvisoInstalada
        {
            public string version { get; set; } = "";
            public string equipo { get; set; } = "";
        }

        [HttpGet("escritorio")]
        // Última versión publicada. 404 si todavía no se publicó ninguna.
        public ActionResult<VersionEscritorio> GetUltima()
        {
            var v = LeerManifiesto();
            if (v == null) return NotFound("No hay ninguna versión publicada.");
            return Ok(v);
        }

        [HttpGet("escritorio/descargar")]
        // El zip de la última versión
        public ActionResult Descargar()
        {
            var v = LeerManifiesto();
            if (v == null) return NotFound("No hay ninguna versión publicada.");

            // El nombre viene del manifiesto, pero igual se controla para no servir nada fuera de la carpeta
            if (!nombreZipValido.IsMatch(v.archivo)) return StatusCode(500, "Nombre de archivo inválido en el manifiesto.");
            var ruta = Path.Combine(carpeta, v.archivo);
            if (!System.IO.File.Exists(ruta)) return NotFound($"Falta el archivo {v.archivo} en el servidor.");

            return PhysicalFile(ruta, "application/zip", v.archivo, enableRangeProcessing: true);
        }

        [HttpPost("escritorio/instalada")]
        // Cada local avisa qué versión tiene al arrancar
        public ActionResult PostInstalada([FromBody] AvisoInstalada aviso)
        {
            string sucursal = User.FindFirst("id_sucursal")?.Value ?? User.Identity?.Name ?? "?";
            string equipo = Limpiar(aviso.equipo, 60);
            string version = Limpiar(aviso.version, 30);

            lock (bloqueo)
            {
                Directory.CreateDirectory(carpeta);
                var lista = LeerInstaladas();
                var fila = lista.FirstOrDefault(i => i.sucursal == sucursal && string.Equals(i.equipo, equipo, StringComparison.OrdinalIgnoreCase));
                if (fila == null)
                {
                    fila = new VersionInstalada { sucursal = sucursal, equipo = equipo };
                    lista.Add(fila);
                }
                fila.version = version;
                fila.fecha = DateTime.Now.ToString("yyyy-MM-dd HH:mm");

                var temporal = Path.Combine(carpeta, Instaladas + ".tmp");
                System.IO.File.WriteAllText(temporal, JsonSerializer.Serialize(lista.OrderBy(i => i.sucursal).ThenBy(i => i.equipo), opcionesJson));
                System.IO.File.Move(temporal, Path.Combine(carpeta, Instaladas), overwrite: true);
            }
            return Ok();
        }

        [HttpGet("escritorio/estado")]
        // Última versión publicada y qué tiene instalado cada local (para revisar desde el navegador o Postman)
        public ActionResult GetEstado()
        {
            List<VersionInstalada> lista;
            lock (bloqueo)
            {
                lista = LeerInstaladas();
            }
            return Ok(new { ultima = LeerManifiesto(), instaladas = lista });
        }

        private VersionEscritorio? LeerManifiesto()
        {
            var ruta = Path.Combine(carpeta, Manifiesto);
            if (!System.IO.File.Exists(ruta)) return null;
            try
            {
                // El script lo escribe con BOM en Windows PowerShell 5: se lo saca antes de leer
                var texto = System.IO.File.ReadAllText(ruta).TrimStart('﻿');
                var v = JsonSerializer.Deserialize<VersionEscritorio>(texto, opcionesJson);
                return v == null || string.IsNullOrWhiteSpace(v.version) ? null : v;
            }
            catch (IOException)
            {
                // Se está escribiendo justo ahora: se responde como si no hubiera y el local reintenta más tarde
                return null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private List<VersionInstalada> LeerInstaladas()
        {
            var ruta = Path.Combine(carpeta, Instaladas);
            if (!System.IO.File.Exists(ruta)) return new List<VersionInstalada>();
            try
            {
                return JsonSerializer.Deserialize<List<VersionInstalada>>(System.IO.File.ReadAllText(ruta), opcionesJson) ?? new List<VersionInstalada>();
            }
            catch (JsonException)
            {
                return new List<VersionInstalada>();
            }
        }

        private static string Limpiar(string? texto, int largo)
        {
            texto = (texto ?? "").Trim();
            texto = new string(texto.Where(c => !char.IsControl(c)).ToArray());
            return texto.Length > largo ? texto.Substring(0, largo) : texto;
        }
    }
}
