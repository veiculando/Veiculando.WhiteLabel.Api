using System.Data.Entity;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Veiculando.Domain.Enums;
using Veiculando.WhiteLabel.Api.Configurations;
using Veiculando.WhiteLabel.Api.Middleware;

namespace Veiculando.WhiteLabel.Api.Controllers
{
    /// <summary>
    /// VEI-RD-35a: tipos de suporte e formatos EM USO pelas peças da exibidora. Só
    /// leitura: o catálogo continua sendo mantido no Core. A derivação parte de
    /// <c>Peca → Local → Afiliada</c>, então formato sem peça não aparece.
    /// </summary>
    [ApiController]
    [Route("api/wl")]
    [Authorize(Policy = AuthorizationSetup.PecaGerenciar)]
    public class FormatosController : WlCoreProxyControllerBase
    {
        private readonly ITenantQueries _tenant;

        public FormatosController(ITenantQueries tenant) => _tenant = tenant;

        private IQueryable<Domain.Entities.Peca> PecasAtivas =>
            _tenant.Pecas.Where(p => p.StatusExibicao != StatusExibicaoEnum.Deletado
                && p.Local.StatusExibicao != StatusExibicaoEnum.Deletado);

        [HttpGet("tipos-suporte")]
        public async Task<IActionResult> TiposSuporte(CancellationToken ct)
        {
            var tipos = await PecasAtivas
                .GroupBy(p => new { p.Suporte.Id, p.Suporte.Nome, p.Suporte.Codigo, p.Suporte.Icone, p.Suporte.Ordem })
                .Select(g => new
                {
                    id = g.Key.Id,
                    nome = g.Key.Nome,
                    codigo = g.Key.Codigo,
                    icone = g.Key.Icone,
                    ordem = g.Key.Ordem,
                    pecas = g.Count(),
                    formatos = g.Where(p => p.IdFormatoArteFinal != null).Select(p => p.IdFormatoArteFinal).Distinct().Count()
                })
                .OrderBy(t => t.ordem).ThenBy(t => t.nome)
                .ToListAsync(ct);
            return Ok(tipos);
        }

        [HttpGet("formatos")]
        public async Task<IActionResult> Formatos([FromQuery] int? tipoSuporteId, CancellationToken ct)
        {
            var pecas = PecasAtivas.Where(p => p.IdFormatoArteFinal != null);
            if (tipoSuporteId.HasValue) pecas = pecas.Where(p => p.IdTipoSuporte == tipoSuporteId.Value);

            var uso = await pecas
                .GroupBy(p => p.IdFormatoArteFinal.Value)
                .Select(g => new { id = g.Key, pecas = g.Count() })
                .ToListAsync(ct);
            var ids = uso.Select(u => u.id).ToList();
            // Nome, Dimensao, Resolucao e ExtensoesAceitasArray são calculados no Core:
            // materializa as entidades e reusa, em vez de recalcular no front.
            var formatos = await pecas.Select(p => p.FormatoArteFinal).Distinct()
                .Where(f => ids.Contains(f.Id)).ToListAsync(ct);

            return Ok(formatos
                .Select(f => new
                {
                    id = f.Id,
                    nome = f.Nome,
                    dimensao = f.Dimensao,
                    midiaTipo = f.MidiaTipo.ToString(),
                    largura = f.Largura,
                    altura = f.Altura,
                    resolucao = f.Resolucao,
                    duracao = f.Duracao,
                    extensoesAceitas = f.ExtensoesAceitasArray,
                    pecas = uso.First(u => u.id == f.Id).pecas
                })
                .OrderBy(f => f.midiaTipo).ThenBy(f => f.largura).ThenBy(f => f.altura));
        }
    }
}
