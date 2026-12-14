using System;
using System.Data.Entity;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Veiculando.Data.Contexts;
using Veiculando.Domain.Entities.WhiteLabel;
using Veiculando.Domain.Enums;

namespace Veiculando.WhiteLabel.Api.Middleware
{
    public sealed class WlTenantInfo
    {
        public int AfiliadaId { get; set; }
        public string Host { get; set; }
        public WlDominioTipoEnum Tipo { get; set; }
    }

    public sealed class WlBrandingPublico
    {
        public string NomeExibicao { get; set; }
        public string LogoUrl { get; set; }
        public string FaviconUrl { get; set; }
        public string PrimaryColor { get; set; }
        public string SecondaryColor { get; set; }
        public string AccentColor { get; set; }
        public string FooterText { get; set; }
        public string SeoTitle { get; set; }
        public string SeoDescription { get; set; }

        /// <summary>
        /// WhatsApp de suporte da exibidora, só dígitos com DDI 55 (ex.: 5511944774353), ou null.
        /// Vem do celular cadastrado na afiliada (VEI-SUP-82). É contato público, como o rodapé.
        /// </summary>
        public string Whatsapp { get; set; }

        /// <summary>Normaliza o celular da afiliada para o formato do wa.me; null se não for celular BR válido.</summary>
        public static string NormalizarWhatsapp(string celular)
        {
            if (string.IsNullOrWhiteSpace(celular)) return null;
            var digitos = new string(celular.Where(char.IsDigit).ToArray());
            if (digitos.StartsWith("55") && digitos.Length is 12 or 13) digitos = digitos.Substring(2);
            if (digitos.StartsWith("0")) digitos = digitos.TrimStart('0');
            return digitos.Length is 10 or 11 ? "55" + digitos : null;
        }

        /// <summary>Módulo CMS ligado para esta afiliada (VEI-RD-19b). O front só mostra o grupo Marketing com true.</summary>
        public bool CmsHabilitado { get; set; }

        /// <summary>URL pública da LP, sem barra final; null quando o CMS está desligado.</summary>
        public string CmsSiteUrl { get; set; }

        /// <summary>
        /// Cópia com os campos do CMS preenchidos.
        /// </summary>
        /// <remarks>
        /// Cópia, e não atribuição: a instância vem do IMemoryCache do
        /// <see cref="WlTenantResolver"/> e é compartilhada entre requisições.
        /// MemberwiseClone copia também qualquer campo de branding que venha a
        /// ser acrescentado, sem precisar lembrar de atualizar esta cópia.
        /// </remarks>
        public WlBrandingPublico ComCms(bool habilitado, string siteUrl)
        {
            var copia = (WlBrandingPublico)MemberwiseClone();
            copia.CmsHabilitado = habilitado;
            copia.CmsSiteUrl = habilitado ? siteUrl : null;
            return copia;
        }
    }

    public interface IWlTenantResolver
    {
        Task<WlTenantInfo> ResolverAsync(string host);
        Task<WlBrandingPublico> ObterBrandingAsync(int afiliadaId);
        void InvalidarDominio(string host);
        void InvalidarBranding(int afiliadaId);
    }

    public sealed class WlTenantResolver : IWlTenantResolver
    {
        private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(5);
        private readonly VeiculandoDataContext _db;
        private readonly IMemoryCache _cache;

        public WlTenantResolver(VeiculandoDataContext db, IMemoryCache cache)
        {
            _db = db;
            _cache = cache;
        }

        public async Task<WlTenantInfo> ResolverAsync(string host)
        {
            var normalizado = WlHostNormalizer.Normalizar(host);
            var key = $"WlDominio:{normalizado}";
            if (_cache.TryGetValue(key, out WlTenantInfo cached)) return cached;

            var tenant = await _db.WlDominios
                .AsNoTracking()
                .Where(x => x.Host == normalizado
                         && x.Estado == WlDominioEstadoEnum.Active
                         && x.StatusExibicao == StatusExibicaoEnum.Ativo)
                .Select(x => new WlTenantInfo
                {
                    AfiliadaId = x.AfiliadaId,
                    Host = x.Host,
                    Tipo = x.Tipo
                })
                .SingleOrDefaultAsync();

            if (tenant != null) _cache.Set(key, tenant, CacheDuration);
            return tenant;
        }

        public async Task<WlBrandingPublico> ObterBrandingAsync(int afiliadaId)
        {
            if (afiliadaId <= 0) throw new ArgumentOutOfRangeException(nameof(afiliadaId));
            var key = $"WlBranding:{afiliadaId}";
            if (_cache.TryGetValue(key, out WlBrandingPublico cached)) return cached;

            var branding = await _db.WlConfiguracoes
                .AsNoTracking()
                .Where(x => x.AfiliadaId == afiliadaId
                         && x.StatusExibicao == StatusExibicaoEnum.Ativo)
                .Select(x => new WlBrandingPublico
                {
                    NomeExibicao = x.NomeExibicao,
                    LogoUrl = x.LogoUrl,
                    FaviconUrl = x.FaviconUrl,
                    PrimaryColor = x.PrimaryColor,
                    SecondaryColor = x.SecondaryColor,
                    AccentColor = x.AccentColor,
                    FooterText = x.FooterText,
                    SeoTitle = x.SeoTitle,
                    SeoDescription = x.SeoDescription
                })
                .SingleOrDefaultAsync();

            if (branding != null)
            {
                var celular = await _db.Afiliadas.AsNoTracking()
                    .Where(a => a.Id == afiliadaId)
                    .Select(a => a.Celular.Numero)
                    .SingleOrDefaultAsync();
                branding.Whatsapp = WlBrandingPublico.NormalizarWhatsapp(celular);
                _cache.Set(key, branding, CacheDuration);
            }
            return branding;
        }

        public void InvalidarDominio(string host) =>
            _cache.Remove($"WlDominio:{WlHostNormalizer.Normalizar(host)}");

        public void InvalidarBranding(int afiliadaId) =>
            _cache.Remove($"WlBranding:{afiliadaId}");
    }
}
