using System.Data.Entity;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Veiculando.Data.Contexts;
using Veiculando.Domain.Entities.OrdensServico;

namespace Veiculando.WhiteLabel.Api.Services;

/// <summary>
/// VEI-RD-185: período da ordem e coordenada do local da peça, para a regra
/// de presença (100 m e datas) da colagem e da foto de campo.
/// </summary>
public static class CampoPresenca
{
    public static async Task<ContextoPresencaCampo> ContextoAsync(VeiculandoDataContext db, int idOrdem, int idPeca,
        CancellationToken ct)
    {
        var dados = await db.OrdensServico.AsNoTracking().Where(o => o.Id == idOrdem)
            .SelectMany(o => o.Pecas.Where(p => p.IdPeca == idPeca).Select(p => new
            {
                o.Periodo.DataInicio,
                o.Periodo.DataFim,
                Latitude = (double?)p.Peca.Local.GeoLocalizacao.Latitude,
                Longitude = (double?)p.Peca.Local.GeoLocalizacao.Longitude,
            }))
            .FirstOrDefaultAsync(ct);
        return dados == null ? null : new ContextoPresencaCampo(dados.DataInicio, dados.DataFim, dados.Latitude, dados.Longitude);
    }
}
