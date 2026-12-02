using System.Data.Entity;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Veiculando.Data.Contexts;
using Veiculando.Domain.Enums;
using Veiculando.WhiteLabel.Api.Configurations;
using Veiculando.WhiteLabel.Api.Middleware;

namespace Veiculando.WhiteLabel.Api.Controllers
{
    [ApiController]
    [Route("api/wl/[controller]")]
    [Authorize]
    public class LookupsController : ControllerBase
    {
        private readonly VeiculandoDataContext _db;
        private readonly ITenantQueries _tenant;
        private readonly IConfiguration _configuration;

        public LookupsController(VeiculandoDataContext db, ITenantQueries tenant, IConfiguration configuration)
        {
            _db = db;
            _tenant = tenant;
            _configuration = configuration;
        }

        /// <summary>
        /// Chave do Google Maps para o mapa do wizard de Local (VEI-RD-87).
        /// </summary>
        /// <remarks>
        /// <para><b>Por que autenticado, e não em <c>ConfigController/branding</c>.</b>
        /// Aquele controller é <c>[AllowAnonymous]</c> de propósito — o branding
        /// precisa aparecer antes do login — e seu próprio comentário afirma que
        /// "nada ali pode ser sensível". Uma chave de API, mesmo restrita por
        /// referrer, não pertence a uma rota anônima; aqui ela só chega a quem já
        /// tem sessão.</para>
        ///
        /// <para><b>Por que não é "por afiliada" ainda.</b> O plano tático pede
        /// confirmar "a chave por tenant" (ADR-WL-006), mas uma chave por afiliada
        /// exigiria uma coluna nova em <c>WlConfiguracoes</c> — migration no repo
        /// <c>Veiculando</c> (Core), fora do escopo desta Ordem 5 (que só toca
        /// <c>Veiculando.WhiteLabel.Api</c> e <c>Veiculando.WhiteLabel.Exibidora</c>,
        /// ver seção 0 do plano). Por ora é uma chave única da plataforma, vinda de
        /// configuração do servidor — nunca hardcoded no bundle do frontend, que é
        /// a parte acionável sem tocar o Core. Tornar por-afiliada é trabalho novo,
        /// não desta Ordem.</para>
        ///
        /// <para>Sem chave configurada, devolve <c>null</c> — a tela do wizard trata
        /// isso caindo para entrada manual de coordenadas, nunca quebrando o
        /// formulário (mesma regra que já vale para falha de CEP/geocoding).</para>
        /// </remarks>
        [HttpGet("mapa-config")]
        public IActionResult GetMapaConfig()
        {
            var chave = _configuration["GoogleMapsApiKey"];
            return Ok(new { googleMapsApiKey = string.IsNullOrWhiteSpace(chave) ? null : chave });
        }

        [HttpGet("cidades")]
        public async Task<IActionResult> GetCidades()
        {
            var afiliadaId = _tenant.AfiliadaId;
            var cidades = await _tenant.Locais
                .Where(l => l.StatusExibicao == StatusExibicaoEnum.Ativo)
                .Select(l => new { l.Cidade.Id, l.Cidade.Nome, l.Cidade.Estado.Sigla })
                .Distinct()
                .ToListAsync();

            return Ok(cidades);
        }

        // VEI-SUP-66: cadastro de local. Catalogo nacional, sem recorte por inventario:
        // a exibidora precisa poder cadastrar em cidade onde ainda nao tem local.
        [HttpGet("cidades-cadastro")]
        [Authorize(Policy = AuthorizationSetup.PecaGerenciar)]
        public async Task<IActionResult> GetCidadesCadastro()
        {
            var cidades = await _db.Cidades
                .Where(c => c.StatusExibicao == StatusExibicaoEnum.Ativo)
                .OrderBy(c => c.Estado.Sigla).ThenBy(c => c.Nome)
                .Select(c => new { c.Id, c.Nome, c.Estado.Sigla })
                .ToListAsync();

            return Ok(cidades);
        }

        [HttpGet("formatos")]
        public async Task<IActionResult> GetFormatos()
        {
            var formatos = await _tenant.Pecas
                .Where(p => p.StatusExibicao == StatusExibicaoEnum.Ativo)
                .Select(p => new { p.Formato.Largura, p.Formato.Altura })
                .Distinct()
                .ToListAsync();

            return Ok(formatos);
        }

        [HttpGet("suportes")]
        public async Task<IActionResult> GetSuportes()
        {
            var suportes = await _db.TiposSuporte
                .Where(s => s.StatusExibicao == StatusExibicaoEnum.Ativo)
                .Select(s => new { s.Id, s.Nome })
                .ToListAsync();

            return Ok(suportes);
        }

        [HttpGet("segmentos")]
        public async Task<IActionResult> GetSegmentos()
        {
            var segmentos = await _db.Segmento
                .Select(s => new { s.Id, s.Nome })
                .ToListAsync();

            return Ok(segmentos);
        }

        [HttpGet("pois")]
        public async Task<IActionResult> GetPois()
        {
            var pois = await _db.PoiCategoria
                .Select(p => new { p.Id, p.Nome })
                .ToListAsync();

            return Ok(pois);
        }

        /// <summary>
        /// Bi-semanas/meses ativos, mais recentes primeiro. Filtro opcional por
        /// periodicidade — VEI-RD-86: trocar a Periodicidade na tela de Programação
        /// precisa recarregar as opções de Período Inicial/Final para não deixar o
        /// operador escolher um período de tipo diferente do que selecionou.
        /// </summary>
        /// <remarks>
        /// <c>Periodo.Nome</c> NAO e coluna: e propriedade calculada
        /// (<c>get => RetornaNome()</c>) e esta marcada com <c>Ignore(x =&gt; x.Nome)</c>
        /// no <c>PeriodoMap</c>. Dentro de um <c>Select</c> traduzido para SQL o EF6
        /// lanca NotSupportedException ("The specified type member 'Nome' is not
        /// supported in LINQ to Entities"), e este endpoint respondia 500 sempre —
        /// o dropdown de bi-semana da tela de Programacao nunca carregava.
        ///
        /// <para>Mesma classe do <c>String.Split</c> que quebrava a listagem de
        /// operadores: expressao que so existe em C# usada onde o EF precisa gerar
        /// SQL. A projecao materializa as colunas reais primeiro e o <c>Nome</c> e
        /// calculado depois, ja em memoria.</para>
        ///
        /// <para><c>Periodicidade.Tipo</c> é coluna real (<c>PeriodicidadeMap</c>),
        /// então o filtro entra no <c>Where</c> traduzido — não em memória.</para>
        /// </remarks>
        [HttpGet("periodos")]
        public async Task<IActionResult> GetPeriodos([FromQuery] PeriodicidadeEnum? periodicidade)
        {
            var query = _db.Periodos
                .Where(p => p.StatusExibicao == StatusExibicaoEnum.Ativo);

            if (periodicidade.HasValue)
                query = query.Where(p => p.Periodicidade.Tipo == periodicidade.Value);

            var brutos = await query
                .OrderByDescending(p => p.DataInicio)
                .ToListAsync();

            var periodos = brutos
                .Select(p => new { p.Id, p.Nome, p.DataInicio, p.DataFim })
                .ToList();

            return Ok(periodos);
        }
    }
}
