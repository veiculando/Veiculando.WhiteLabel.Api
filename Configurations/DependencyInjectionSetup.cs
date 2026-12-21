using System.Net.Http;
using MediatR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using System;
using Veiculando.Data.Contexts;
using Veiculando.Domain.Repositories;
using Veiculando.Data.Repositories;
using Veiculando.Shared;
using Veiculando.WhiteLabel.Api.Configurations;
using Veiculando.WhiteLabel.Api.Middleware;
using Veiculando.WhiteLabel.Api.Services;
using Veiculando.WhiteLabel.Api.Services.Cms;

namespace Veiculando.WhiteLabel.Api.Configurations
{
    public static class DependencyInjectionSetup
    {
        public static void AddDependencyInjectionSetup(this IServiceCollection services, IConfiguration configuration)
        {
            // Connection string do core (TP-R2, Tarefa 6).
            //
            // `VeiculandoDataContext` tem construtor sem parâmetros e resolve a
            // conexão por `EnvironmentSettings.ConnectionString` — um campo
            // ESTÁTICO do Veiculando.Shared, não injetado. Nenhum ponto do BFF o
            // preenchia: o campo ficava em string vazia e a primeira consulta ao
            // banco falhava em runtime. Não era um problema de documentação, como
            // o plano supunha; era configuração ausente.
            //
            // Preenchido a partir de `ConnectionStrings:Veiculando`, que em
            // produção deve vir de `ConnectionStrings__Veiculando` no ambiente —
            // a string tem credenciais e não pode ser versionada.
            var connectionString = configuration.GetConnectionString("Veiculando");

            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new InvalidOperationException(
                    "Connection string 'Veiculando' não configurada. Defina a variável de " +
                    "ambiente ConnectionStrings__Veiculando apontando para o banco do core. " +
                    "O valor NÃO deve ser versionado no appsettings.json.");
            }

            // Atribuição a estático: é o contrato do core, não uma escolha daqui.
            // Feito uma vez na composição da aplicação, antes de qualquer request.
            EnvironmentSettings.ConnectionString = connectionString;

            // Contexto de Banco de Dados.
            //
            // Um único contexto, por decisão da ADR-WL-005 revisada: WL_Usuario
            // vive no banco central e não há DbContext WhiteLabel separado. O
            // registro de `WhiteLabelDataContext` que existia aqui apontava para
            // uma classe removida no TP-R0 (ela declarava `name=WLCnnStr`, uma
            // connection string que não estava definida em lugar nenhum) e
            // deixava o BFF sem compilar.
            services.AddScoped<VeiculandoDataContext>();

            // Repositórios do core. Reusar as consultas de lá evita reimplementar
            // regra que já existe — o dashboard, por exemplo, usa
            // ILocalRepository.CountAprovacaoPendente em vez de repetir o COUNT.
            services.AddScoped<ILocalRepository, LocalRepository>();

            // Ordem de Serviço (VEI-RD-88): ProximoNumero/Save/Update e o
            // RetornaPorId com os Includes prontos para o detalhe. A listagem
            // paginada e filtrada continua via ITenantQueries.OrdensServico —
            // este repositório não pagina nem filtra, só resolve por id/afiliada.
            services.AddScoped<IOrdemServicoRepository, OrdemServicoRepository>();

            // Tenant
            services.AddScoped<ITenantContext, TenantContext>();
            services.AddScoped<IWlTenantResolver, WlTenantResolver>();

            // Superfície de consulta já recortada pela afiliada da instância.
            // Os controllers consultam por aqui em vez de tocar os DbSets crus: o
            // filtro de tenant deixa de depender de cada endpoint lembrar de
            // escrevê-lo. Ver ITenantQueries.
            services.AddScoped<ITenantQueries, TenantQueries>();

            // Assinador de referencias de curta duracao: URL temporaria de documento
            // de KYC (VEI-RD-81) e session token de prospeccao (VEI-RD-83).
            services.AddSingleton<IWlLinkTemporario, WlLinkTemporario>();

            // Politica de e-mail corporativo do cadastro publico (VEI-RD-82). Scoped
            // porque le AfiliadaConfiguracao pelo contexto da requisicao.
            services.AddScoped<IWlPoliticaEmailCorporativo, WlPoliticaEmailCorporativo>();

            // Conta de servico resolvida por tenant. IConfiguration pode ser
            // abastecida pelo Azure Key Vault; nenhum segredo e mantido no banco.
            services.AddScoped<ISeedAccountResolver, SeedAccountResolver>();

            // Cache para o JWT do Seed
            services.AddMemoryCache();

            // Recuperação de senha: API key e remetente do SendGrid vêm de
            // Key Vault/environment (WlPasswordEmail__SendGridApiKey,
            // WlPasswordEmail__FromEmail) — nunca do appsettings versionado.
            services.AddOptions<WlPasswordEmailOptions>()
                .Bind(configuration.GetSection("WlPasswordEmail"))
                .Validate(o => o.ConviteValidadeHoras >= 1 && o.ConviteValidadeHoras <= 168,
                    "ConviteValidadeHoras deve estar entre 1 e 168.")
                .ValidateOnStart();
            services.AddScoped<Services.IWlPasswordEmailSender, Services.SendGridWlPasswordEmailSender>();
            services.AddScoped<IWlAppEmailSender, SendGridWlAppEmailSender>();
            services.AddHttpClient<IWlCompanyRegistry, BrasilApiCompanyRegistry>(client =>
            { client.BaseAddress = new Uri("https://brasilapi.com.br/api/cnpj/v1/"); client.Timeout = TimeSpan.FromSeconds(10); });
            services.AddScoped<WlPublicLinks>();
            services.AddScoped<CampoConta>();
            services.AddScoped<Services.VendaDiretaProvisionamento>();
            services.AddScoped<Services.AnuncianteDaCasaProvisionamento>();
            services.AddScoped<Services.CarteiraProspeccao>();
            services.AddScoped<Services.CheckoutPedidos>();
            services.AddScoped<Services.AppCampanhasEscopo>();
            services.AddScoped<Services.RepeticaoPedido>();
            services.AddScoped<Services.ProducaoCampanhaApp>();
            services.AddScoped<Services.ResumoSimulacao>();
            services.AddScoped<Services.CheckingApp>(); // VEI-RD-199

            // Segunda camada de limite do esqueci-senha, por hash do e-mail e
            // independente de IP (ver PasswordResetAttemptGuard). Singleton: o
            // estado é o próprio IMemoryCache, compartilhado entre requisições.
            services.AddSingleton<IPasswordResetAttemptGuard, PasswordResetAttemptGuard>();

            // Client HTTP para o Core
            var coreApiUrl = configuration.GetValue<string>("CoreApiUrl") ?? "https://localhost:44321/";
            services.AddHttpClient<IVeiculandoApiClient, VeiculandoApiClient>(client => 
            {
                client.BaseAddress = new Uri(coreApiUrl);
            });

            // Cadastro de Local/Peça delegado ao core (ver CoreCadastroService)
            services.AddScoped<ICoreCadastroService, CoreCadastroService>();

            // Fonte única de receita, compartilhada entre Dashboard e Relatórios
            // (VEI-RD-85/92) — ver ReceitaService.
            services.AddScoped<IReceitaService, ReceitaService>();

            // PDF de PI. O FileServer é alcançado SOMENTE por aqui: ele não tem
            // [Authorize] e busca a PI só pelo código, sem AfiliadaId, então a
            // URL dele nunca pode chegar ao browser (ver IWlPiPdfSource).
            //
            // `FileServerUrl` é a chave nova — é o nome que o
            // preview/docker-compose.preview.yml já usa. O env var FILE_SERVER_URL
            // continua sendo lido para não quebrar deploys que ainda o definem.
            var fileServerUrl = configuration.GetValue<string>("FileServerUrl")
                ?? Environment.GetEnvironmentVariable("FILE_SERVER_URL")
                ?? "https://fileserver.veiculando.com.br/";

            services.AddHttpClient<IWlPiPdfSource, FileServerPiPdfSource>(client =>
            {
                client.BaseAddress = new Uri(fileServerUrl.EndsWith("/") ? fileServerUrl : fileServerUrl + "/");
            });
            // Imagens legadas do app de campo (VEI-RD-154d), pela mesma barreira.
            services.AddHttpClient<IWlArquivoLegado, FileServerArquivoLegado>(client =>
            {
                client.BaseAddress = new Uri(fileServerUrl.EndsWith("/") ? fileServerUrl : fileServerUrl + "/");
            });
            // VEI-SUP-25: segredo do upload, igual ao do FileServer. Vazio = sem cabeçalho.
            var chaveUpload = configuration.GetValue<string>("FileServer:UploadKey");
            // Arte final do App (VEI-RD-166a): mesma rota upload/conteudo do Core, até 25 MB.
            services.AddHttpClient<IArteFinalFileServer, FileServerArteFinal>(client =>
            {
                client.BaseAddress = new Uri(fileServerUrl.EndsWith("/") ? fileServerUrl : fileServerUrl + "/");
                client.Timeout = TimeSpan.FromSeconds(120);
                ChaveUploadFileServer.Aplicar(client, chaveUpload);
            });
            services.AddHttpClient<IFotoPecaFileServer, FileServerFotoPeca>(client =>
            {
                client.BaseAddress = new Uri(fileServerUrl.EndsWith("/") ? fileServerUrl : fileServerUrl + "/");
                // Upload de foto de até 10 MB pela rota do Core; com 15s, rede lenta pode virar 503.
                client.Timeout = TimeSpan.FromSeconds(60);
                ChaveUploadFileServer.Aplicar(client, chaveUpload);
            });

            // VEI-RD-171e: foto de checking do app de campo também no FileServer legado.
            var fileServerPublico = configuration.GetValue<string>("FileServerPublicUrl") ?? "https://file.veiculando.com.br";
            services.AddHttpClient(nameof(FileServerChecking), client =>
            {
                client.BaseAddress = new Uri(fileServerUrl.EndsWith("/") ? fileServerUrl : fileServerUrl + "/");
                client.Timeout = TimeSpan.FromSeconds(60);
                ChaveUploadFileServer.Aplicar(client, chaveUpload);
            });
            services.AddScoped<ICheckingFileServer>(sp => new FileServerChecking(
                sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(FileServerChecking)), fileServerPublico));
            services.AddScoped<CheckingFotoLegado>();

            // Validação de arquivos (magic bytes + tamanho).
            services.AddSingleton<IFileValidationService, FileValidationService>();
            services.AddSingleton<AppLoginAttemptGuard>();
            services.AddSingleton<IWlUploadStorage, AzureWlUploadStorage>();
            services.AddScoped<WlUploadPipeline>();
            services.AddSingleton<FotoPecaTrava>();
            services.AddScoped<WlUploadReferences>();
            services.AddHostedService<WlUploadReconciler>();
            // VEI-RD-161: rascunho da carteira parado não deixa Cliente ativo no Core.
            services.AddScoped<CarteiraRascunhoLimpeza>();
            services.AddScoped<RepresentacaoRascunhoLimpeza>();
            services.AddHostedService<CarteiraRascunhoAgendador>();

            // CMS da Aurum (VEI-RD-19). Sem Cms:SupabaseUrl e Cms:ServiceRoleKey, ou
            // com a afiliada fora de Cms:AfiliadasHabilitadas, api/wl/cms/* responde
            // 404 e o branding expõe cmsHabilitado false. Os valores vêm do
            // environment do Snaps (CMS_*) via compose; nunca do appsettings.
            services.Configure<CmsOptions>(configuration.GetSection(CmsOptions.Secao));
            services.AddSingleton<CmsConfiguracao>();
            services.AddScoped<ICmsHabilitacao, CmsHabilitacao>();
            services.AddScoped<CmsIndisponivelFiltro>();

            // Sem BaseAddress: o client monta a URL a partir da CmsConfiguracao,
            // que pode estar vazia numa instância com o módulo desligado.
            services.AddHttpClient<ISupabaseCmsClient, SupabaseCmsClient>(client =>
                client.Timeout = SupabaseCmsClient.Timeout);

            // Auditoria, troca de arquivo e varredura (VEI-RD-19f).
            services.TryAddSingleton(TimeProvider.System);
            services.AddScoped<ICmsAuditoria, CmsAuditoria>();
            services.AddScoped<CmsObjetos>();
            services.AddScoped<CmsTrocaArquivo>();
            services.AddScoped<CmsVarreduraArquivos>();
            services.AddSingleton<CmsVarreduraAgendador>();
            services.AddSingleton<ICmsVarreduraAgendador>(sp => sp.GetRequiredService<CmsVarreduraAgendador>());
            services.AddHostedService(sp => sp.GetRequiredService<CmsVarreduraAgendador>());

            // Controllers de api/wl/cms/* (VEI-RD-19e).
            services.AddScoped<Controllers.Cms.CmsDependencias>();

            // Não há filtro de sanitização de entrada por lista de padrões, e a
            // ausência é deliberada.
            //
            // Havia um `InputSanitizationFilter` registrado aqui e aplicado via
            // [ServiceFilter] nos controllers de escrita. Ele lia
            // `context.ActionArguments` e chamava `param.Value?.ToString()` —
            // que, num objeto complexo, devolve o NOME DO TIPO
            // ("...WlUsuarioCreateDto"), não o conteúdo dos campos. Ou seja:
            // nenhum corpo de request era inspecionado. Só parâmetros primitivos
            // de rota e query passavam pela lista.
            //
            // Fazê-lo varrer o grafo do objeto resolveria a inspeção e criaria
            // problema pior: a lista continha ";" e "--", então um endereço como
            // "Av. Paulista, 1000; loja 2" passaria a ser recusado com 400.
            //
            // As duas ameaças que a lista mirava já têm defesa real e específica:
            //  - SQL injection: todas as consultas do BFF são via EF (LINQ ou
            //    parâmetros), nunca concatenação de SQL.
            //  - XSS: tratado na SAÍDA, no Angular, que escapa por padrão em
            //    interpolação e property binding. O Exibidora não usa innerHTML,
            //    DomSanitizer nem bypassSecurityTrust em lugar nenhum — não há
            //    ponto de escape para reintroduzir o risco.
            //
            // Validação de entrada continua existindo onde é específica e não gera
            // falso positivo: whitelist de permissões (WlPermissoesValidas), tamanho
            // mínimo de senha, magic bytes de arquivo e as regras do domínio.
        }
    }
}

