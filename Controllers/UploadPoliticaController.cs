using System.Linq;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Veiculando.Shared.Uploads;

namespace Veiculando.WhiteLabel.Api.Controllers;

/// <summary>
/// VEI-RD-156e: a PoliticaUpload do Core para as telas (App, Exibidora e app de campo) mostrarem
/// formatos e limite e recusarem antes do envio. Um formato novo na regra aparece aqui sozinho.
/// </summary>
[ApiController]
[Route("api/wl/uploads/politica")]
[AllowAnonymous]
public sealed class UploadPoliticaController : ControllerBase
{
    [HttpGet]
    [ResponseCache(Duration = 3600)]
    public IActionResult Get() => Ok(PoliticaUpload.Todas.Select(r => new
    {
        r.Tipo,
        r.Nome,
        r.Extensoes,
        tiposMime = r.Extensoes.Select(PoliticaUpload.ContentTypeDe).Distinct(),
        r.LimiteBytes,
        r.LimiteMb,
        formatos = r.FormatosTexto,
        aceita = string.Join(",", r.Extensoes.Select(e => "." + e)),
    }));
}
