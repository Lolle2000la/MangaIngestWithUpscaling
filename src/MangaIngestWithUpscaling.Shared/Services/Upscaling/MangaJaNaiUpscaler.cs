using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;
using MangaIngestWithUpscaling.Shared.Services.Inference;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MangaIngestWithUpscaling.Shared.Services.Upscaling;

[RegisterScoped]
public class MangaJaNaiUpscaler(
    IMangaJaNaiWorkerClient workerClient,
    IOnnxSessionFactory sessionFactory,
    ILogger<MangaJaNaiUpscaler> logger,
    IOptions<UpscalerConfig> sharedConfig,
    IFileSystem fileSystem,
    IMetadataHandlingService metadataHandling,
    IUpscalerJsonHandlingService upscalerJsonHandlingService,
    IImageResizeService imageResizeService,
    IStringLocalizer<MangaJaNaiUpscaler> localizer
) : IUpscaler, ISpoolContextUpscaler, IUpscalerWithMetadata, IPreprocessingOverrideUpscaler
{
    internal record ModelPackage(
        string ZipUrl,
        string ZipHash,
        Dictionary<string, string> ExpectedFileHashes,
        string? PrecisionSuffix = null
    );

    private static readonly ModelPackage PageBreakDetectorPackage = new(
        "https://github.com/Lolle2000la/manga-vert-split-nn/releases/download/1.0.0/page_break_detector.onnx.zip",
        "122c184da5b4de58f68e91d25cfb07d684ea58b016727b8182af2193addc2e77",
        new Dictionary<string, string>
        {
            {
                "page_break_detector.onnx",
                "974686b591317739ff493f94c3f284c45c4b6b21f3acffac1ec7643b1ab481ae"
            },
        }
    );

    internal static readonly List<ModelPackage> Fp16ModelPackages =
    [
        new(
            "https://github.com/Lolle2000la/MangaJaNai/releases/download/v3.0.0-onnx/MangaJaNai_V1_FP16_ONNX.zip",
            "c0b4fd81f6368c1c34d9fb82e2033bb00754abc5a2a7ed1bbddf0ac9fe6837f3",
            new Dictionary<string, string>
            {
                {
                    "2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx",
                    "e9e841d06f5fe7e48f67fef7199b67b000702b3e2988f4af5d76a90a6a1acb9c"
                },
                {
                    "2x_MangaJaNai_1300p_V1_ESRGAN_75k.onnx",
                    "7f4cdecefd4ce2bdacaf551f2b5ca3c5bcb8bd10ddd917328de9b7917bd8919f"
                },
                {
                    "2x_MangaJaNai_1400p_V1_ESRGAN_70k.onnx",
                    "2f6eaae8cb6718468c83c34b44009d655914e7ffb32ffa9be43f87480e16e253"
                },
                {
                    "2x_MangaJaNai_1500p_V1_ESRGAN_90k.onnx",
                    "afd6e8e2765b5cdb4751f5d4e05428407a19f010a46dc6872ba05990376a7b4b"
                },
                {
                    "2x_MangaJaNai_1600p_V1_ESRGAN_90k.onnx",
                    "436b6d3496b8c8063937ba42bec01aea9129ba650666ccca9c5658ac00d277f7"
                },
                {
                    "2x_MangaJaNai_1920p_V1_ESRGAN_70k.onnx",
                    "9c7cb1f6dffbdc8c17f634a0f4bce946958bf58b7b1295db273436e077fa6c82"
                },
                {
                    "2x_MangaJaNai_2048p_V1_ESRGAN_95k.onnx",
                    "67aa004413115673fd032cb2a995281e23c9ce35aa12405df23bfaf80b5021fa"
                },
                {
                    "4x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx",
                    "35c34e4e846239421ec874c9bac1d8a0c4f5cccfbd39af028292ef0e438671e7"
                },
                {
                    "4x_MangaJaNai_1300p_V1_ESRGAN_75k.onnx",
                    "3bac04e572ee70efbcfcb5e03659426d6c921f9d5fc851118ab76880902dd2e8"
                },
                {
                    "4x_MangaJaNai_1400p_V1_ESRGAN_105k.onnx",
                    "5e34e632a790a7a22be3b67d106e26c88af28caa72ce57b0553b1ea3a01f6225"
                },
                {
                    "4x_MangaJaNai_1500p_V1_ESRGAN_105k.onnx",
                    "0207630b16f5898d502007e7cc7f9ae176607afad3fa106a0770fefbdf2f19de"
                },
                {
                    "4x_MangaJaNai_1600p_V1_ESRGAN_70k.onnx",
                    "dc945390d875e708307b171519bb1afb56e265a078ae9f74498de0f7c1fa02e7"
                },
                {
                    "4x_MangaJaNai_1920p_V1_ESRGAN_105k.onnx",
                    "9c66ec4b7dc80cfc12e9679399ea365f1ab15e812b99ef311151f89217ce55e6"
                },
                {
                    "4x_MangaJaNai_2048p_V1_ESRGAN_70k.onnx",
                    "5de460fe67f132269332b1f1efce48c28cb6e53951f476338ca1ce855eb95c8a"
                },
            }
        ),
        new(
            "https://github.com/Lolle2000la/MangaJaNai/releases/download/v3.0.0-onnx/IllustrationJaNai_V1_FP16_ONNX.zip",
            "1235d52be648aa4f40e18dd66ec5d02871a1527a292d5ca91f24ef013cc6feab",
            new Dictionary<string, string>
            {
                {
                    "2x_IllustrationJaNai_V1_ESRGAN_120k.onnx",
                    "7cb8e9aa0f104fd36eed22feb638bc4fa39d541f30dd7944368cb024c71e4343"
                },
                {
                    "4x_IllustrationJaNai_V1_DAT2_190k.onnx",
                    "b700aa1a64b6a6fbdeba756be1badf323fda09bcec874c29f3f58b5579e38132"
                },
                {
                    "4x_IllustrationJaNai_V1_ESRGAN_135k.onnx",
                    "d9f5adbe67a48534910064436e92baec7cd1feadce720b17ce9bd10dcddbeeb6"
                },
            }
        ),
        new(
            "https://github.com/Lolle2000la/MangaJaNai/releases/download/v3.0.0-onnx/4x_IllustrationJaNai_V2standard_FP16_ONNX.zip",
            "59be9e46b32f21fa689ccd99c17f4ea89613a21aa946265e8c8003c2a25fe153",
            new Dictionary<string, string>
            {
                {
                    "2x_IllustrationJaNai_V2standard_FDAT_M_unshuffle_40k.onnx",
                    "296a17a440ff2f0d2b1dd9d61031ad40a367bb34a980d05db3ca6871effbe152"
                },
                {
                    "4x_IllustrationJaNai_V2standard_DAT2_27k.onnx",
                    "77866ea12664c0e1c1a803ff6dc626a48d1bd1ef7285627fb612c24fb9c6f66b"
                },
                {
                    "4x_IllustrationJaNai_V2standard_FDAT_M_52k.onnx",
                    "06f9af8df4fd5acc1f4e165b00eec94c5c4ea5a639292d8599ac17dcd0cb99c1"
                },
                {
                    "4x_IllustrationJaNai_V2standard_FDAT_XL_18k.onnx",
                    "b3e0d9fa5e95c720567767f55d5d3177b65090962de1c7d0bfb159cf24788b78"
                },
            }
        ),
        new(
            "https://github.com/Lolle2000la/MangaJaNai/releases/download/v3.0.0-onnx/IllustrationJaNai_V3denoise_FP16_ONNX.zip",
            "b38fd21c3d5b7e3f21a0844cb1012b7cad7b34e5fbb614cd687205fa76eec9bb",
            new Dictionary<string, string>
            {
                {
                    "2x_IllustrationJaNai_V3denoise_FDAT_M_unshuffle_30k_fp16.onnx",
                    "b1a6d9137b2dd8215e5b12e3233605e942b115be0aa41d869be2d8ccaef58e54"
                },
                {
                    "2x_IllustrationJaNai_V3denoise_SPAN_S_30k_fp16.onnx",
                    "1b96dd10e3241eeb76ce149342870f86e511ad861abba621b01d561cceca0f82"
                },
                {
                    "4x_IllustrationJaNai_V3denoise_DAT2_27k_bf16.onnx",
                    "5c313112b090d8eba97314e809e9b5508a09dea55cb49152173f90447022c520"
                },
                {
                    "4x_IllustrationJaNai_V3denoise_FDAT_M_47k_fp16.onnx",
                    "0cdc6f2597931fcddf5f5e6cc01b071b9f6da890b16db4b34a178f2757dd6989"
                },
                {
                    "4x_IllustrationJaNai_V3denoise_FDAT_XL_32k_bf16.onnx",
                    "d68de1754384eb4cb42f4a2891e570d939c6590c712c880c0e297bce34383ae6"
                },
            }
        ),
        new(
            "https://github.com/Lolle2000la/MangaJaNai/releases/download/v3.0.0-onnx/IllustrationJaNai_V3detail_FP16_ONNX.zip",
            "f0142a0781a3a9d9ae1eda4ed0af6a12300649719441a1a54b917e7ee3a02134",
            new Dictionary<string, string>
            {
                {
                    "2x_IllustrationJaNai_V3detail_FDAT_M_unshuffle_40k_fp16.onnx",
                    "ae263428f29eb775fa0a190de6edece9e1e56409162b6f29099f3c9986e84705"
                },
                {
                    "2x_IllustrationJaNai_V3detail_SPAN_S_40k_fp16.onnx",
                    "77434949223b70bccd95869c1d52111397180cc9d23b18ef9585f9dc85c238e3"
                },
                {
                    "4x_IllustrationJaNai_V3detail_DAT2_28k_bf16.onnx",
                    "ea850b31d42775e964ce4655e0710eeb058f0a27c35e2f7cf5fd6f52bcb21082"
                },
                {
                    "4x_IllustrationJaNai_V3detail_FDAT_M_40k_fp16.onnx",
                    "e3e576f8822612c50a5967c36a87cdebf32470f206675cf6de7735d29e7c01ef"
                },
                {
                    "4x_IllustrationJaNai_V3detail_FDAT_XL_27k_bf16.onnx",
                    "cdab4d3c34b3bc77c618f6af8a73da76602f05b14c438561a49247440ab89301"
                },
                {
                    "4x_IllustrationJaNai_V3detail_HAT_L_28k_bf16.onnx",
                    "0d7de5ec99c6d2d2bc523132d72849900d858a90b4d5116d1329dae141d53357"
                },
            }
        ),
    ];

    internal static readonly List<ModelPackage> Fp32ModelPackages =
    [
        new(
            "https://github.com/Lolle2000la/MangaJaNai/releases/download/v3.0.0-onnx/MangaJaNai_V1_ONNX.zip",
            "2f640c2debcd99618890a5b115e7d6790f2c3de110fc5e15bedcf622c2b4b190",
            new Dictionary<string, string>
            {
                {
                    "2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx",
                    "c827cc5093c4b52137a045e13186a6156e17c956c2e093b8176a683784e8bd7f"
                },
                {
                    "2x_MangaJaNai_1300p_V1_ESRGAN_75k.onnx",
                    "97a0ea9069ac5f2e321c6a29ea128b94ddb62952acb9bc590d01f1ae43dab109"
                },
                {
                    "2x_MangaJaNai_1400p_V1_ESRGAN_70k.onnx",
                    "36bc722effe99547e1c8f7d07540c9f9c1661bd1c08f4856dbd12b5662568195"
                },
                {
                    "2x_MangaJaNai_1500p_V1_ESRGAN_90k.onnx",
                    "8b2ae07d0299888aec0eef5e0593b78aed1ebabe4796942bca35d8f103a52799"
                },
                {
                    "2x_MangaJaNai_1600p_V1_ESRGAN_90k.onnx",
                    "787a24e17363c2eb148c8ba3967dbc02fb3c285bcf8ed6df3fd45b08e9305057"
                },
                {
                    "2x_MangaJaNai_1920p_V1_ESRGAN_70k.onnx",
                    "de2849f24f4007662315df231cea49597a6760cdc7c746f5db0d46dd4e8683af"
                },
                {
                    "2x_MangaJaNai_2048p_V1_ESRGAN_95k.onnx",
                    "807473a147a603fab5134fed6dcd5604a851da0dfd7412252a77622e83206320"
                },
                {
                    "4x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx",
                    "41f44fab59abb4c67691e036e1770f96d2a60d7d0d4306b05ecc205fc5c82ef3"
                },
                {
                    "4x_MangaJaNai_1300p_V1_ESRGAN_75k.onnx",
                    "f78c4743ee609fe6580ff145fd201566693238bb9c831fb21d6da10565703a47"
                },
                {
                    "4x_MangaJaNai_1400p_V1_ESRGAN_105k.onnx",
                    "f9b2b67e786eee60fac72034b44f1ba24b291387ec446c809ac9e8e4b47ef353"
                },
                {
                    "4x_MangaJaNai_1500p_V1_ESRGAN_105k.onnx",
                    "faae3b6a2d9519f5302aa20859108b08107e9ee3bd295c8a22971a8e0097f8b7"
                },
                {
                    "4x_MangaJaNai_1600p_V1_ESRGAN_70k.onnx",
                    "095327848e672b1e7893d44d9161c72de60dffb1339fa64a639e3cbb3c6c6bf2"
                },
                {
                    "4x_MangaJaNai_1920p_V1_ESRGAN_105k.onnx",
                    "89db719c84f74bf205d6b13be9568e09b13b5c278c08c0d86f025e71009e22a8"
                },
                {
                    "4x_MangaJaNai_2048p_V1_ESRGAN_70k.onnx",
                    "6255e2fc797aa3662d2f8403772263ffea939ba3a6d828a0ffad14453f00d57b"
                },
            },
            ModelFileNames.Fp32Suffix
        ),
        new(
            "https://github.com/Lolle2000la/MangaJaNai/releases/download/v3.0.0-onnx/IllustrationJaNai_V1_ONNX.zip",
            "9696715934533d9f6ca824b0f8eec1057e6df381695daa0a58b0a6378ada1baa",
            new Dictionary<string, string>
            {
                {
                    "2x_IllustrationJaNai_V1_ESRGAN_120k.onnx",
                    "4dbce88e5ec2141f0754d824b01e8fc6621b08b1c5064870c9c18b3a240890f4"
                },
                {
                    "4x_IllustrationJaNai_V1_DAT2_190k.onnx",
                    "8f31cbbe0b567928da459d5dcafe26ca52947aed054852a139ce6b4d1bd09beb"
                },
                {
                    "4x_IllustrationJaNai_V1_ESRGAN_135k.onnx",
                    "ca27ada700d717d01492c7765c672bf6dc57df3395794ff152fdaeca9e9e082f"
                },
            },
            ModelFileNames.Fp32Suffix
        ),
        new(
            "https://github.com/Lolle2000la/MangaJaNai/releases/download/v3.0.0-onnx/4x_IllustrationJaNai_V2standard_ONNX.zip",
            "41d38168f5fe7bb9272390c46223fc7ff251bbcdfcd779f78afd5799c15c82cd",
            new Dictionary<string, string>
            {
                {
                    "2x_IllustrationJaNai_V2standard_FDAT_M_unshuffle_40k.onnx",
                    "8f5844e69102a1703b3cabe72cc3855b3830998b1f962c1131ea4bfa1e8b626b"
                },
                {
                    "4x_IllustrationJaNai_V2standard_DAT2_27k.onnx",
                    "f85903e977949067ffc6dc2362d5daad6bdf58c1c6de388ddc2db6aee8d2dc3f"
                },
                {
                    "4x_IllustrationJaNai_V2standard_FDAT_M_52k.onnx",
                    "499cb918de68ca0af669720e28d0711e7f50b4897a34af8e379f1c0dcb25ac21"
                },
                {
                    "4x_IllustrationJaNai_V2standard_FDAT_XL_18k.onnx",
                    "cc992a6615a2dba0ccaac348b489cbaf9f795e31aed142e30cd23ed289d39428"
                },
            },
            ModelFileNames.Fp32Suffix
        ),
        new(
            "https://github.com/Lolle2000la/MangaJaNai/releases/download/v3.0.0-onnx/IllustrationJaNai_V3denoise_ONNX.zip",
            "d5cbeee6175b34357c1bb02dbab6408f2d7ba5e50919fc81c16a3928edfc4607",
            new Dictionary<string, string>
            {
                {
                    "2x_IllustrationJaNai_V3denoise_FDAT_M_unshuffle_30k_fp16.onnx",
                    "c731f071ef59a823034950de567795f01412b9a64be6fee5f6ed7c2691863798"
                },
                {
                    // Byte-identical to the same file in the fp16 archive: upstream ships one SPAN file
                    // in both zips, so this hash legitimately repeats. Verified against the published
                    // archives (same size, same SHA-256), so it is not a copy-paste slip to "fix".
                    "2x_IllustrationJaNai_V3denoise_SPAN_S_30k_fp16.onnx",
                    "1b96dd10e3241eeb76ce149342870f86e511ad861abba621b01d561cceca0f82"
                },
                {
                    "4x_IllustrationJaNai_V3denoise_DAT2_27k_bf16.onnx",
                    "2cb01660f310676124b1f8542fd5ca18546cf4f98cda88f68b2c086147be1618"
                },
                {
                    "4x_IllustrationJaNai_V3denoise_FDAT_M_47k_fp16.onnx",
                    "d148a4098c6a765dfedf2858440c45298ee5c3b52b432daa69f20796b297a401"
                },
                {
                    "4x_IllustrationJaNai_V3denoise_FDAT_XL_32k_bf16.onnx",
                    "ebaf02b4dfc54e44f620a978f3bc7643570347d42e5a6e95c5afaf22cc88c699"
                },
            },
            ModelFileNames.Fp32Suffix
        ),
        new(
            "https://github.com/Lolle2000la/MangaJaNai/releases/download/v3.0.0-onnx/IllustrationJaNai_V3detail_ONNX.zip",
            "03853d2185ad53c2fe5d38de9ace8a0b2855c6a508baa1d86124a4a2cd289d6f",
            new Dictionary<string, string>
            {
                {
                    "2x_IllustrationJaNai_V3detail_FDAT_M_unshuffle_40k_fp16.onnx",
                    "f1de529a149c3290180e04421dd33e78b471392e2fc29ac382050ffd153a51ec"
                },
                {
                    // Byte-identical to the same file in the fp16 archive: upstream ships one SPAN file
                    // in both zips, so this hash legitimately repeats. Verified against the published
                    // archives (same size, same SHA-256), so it is not a copy-paste slip to "fix".
                    "2x_IllustrationJaNai_V3detail_SPAN_S_40k_fp16.onnx",
                    "77434949223b70bccd95869c1d52111397180cc9d23b18ef9585f9dc85c238e3"
                },
                {
                    "4x_IllustrationJaNai_V3detail_DAT2_28k_bf16.onnx",
                    "02f42062e8d39933083c2d4dd0afe62a2fdb43413cf007ae86669a01b594c443"
                },
                {
                    "4x_IllustrationJaNai_V3detail_FDAT_M_40k_fp16.onnx",
                    "d83e6c2863d525990e6050621d436b42652914cc9c63039249823a0721fbf58a"
                },
                {
                    "4x_IllustrationJaNai_V3detail_FDAT_XL_27k_bf16.onnx",
                    "5d3e6b3c5af465548a33370382ce75ceec0bf9167cd686da9703e883ff9da317"
                },
                {
                    "4x_IllustrationJaNai_V3detail_HAT_L_28k_bf16.onnx",
                    "ad25d22099d549fbd2dd62fc828420525c8cdda51df512ebedc5bbfa25eb2e10"
                },
            },
            ModelFileNames.Fp32Suffix
        ),
    ];

    /// <summary>
    /// Every model file any package expects, with the name it is stored under.
    /// <para>
    /// The resolution lives here rather than at the call sites because it is the same rule the
    /// download path applies: the fp32 archives ship the same file names as the fp16 ones and are
    /// renamed on extraction, so "is this model present" cannot be answered from the archive name
    /// alone.
    /// </para>
    /// </summary>
    internal static IEnumerable<string> ExpectedModelFiles()
    {
        foreach (List<ModelPackage> packages in new[] { Fp32ModelPackages, Fp16ModelPackages })
        {
            foreach (ModelPackage package in packages)
            {
                foreach (string archiveName in package.ExpectedFileHashes.Keys)
                {
                    yield return ModelFileNames.Resolve(archiveName, package.PrecisionSuffix);
                }
            }
        }
    }

    internal IReadOnlyList<ModelPackage> GetModelPackages()
    {
        // Resolve the provider once: it answers two questions here, and probing it per read would
        // put a device discovery behind what looks like a plain property access.
        GpuBackend backend = sessionFactory.GetEffectiveBackend();
        bool useFp16 = sharedConfig.Value.ResolveUseFp16(backend);

        var packages = new List<ModelPackage>();
        packages.AddRange(useFp16 ? Fp16ModelPackages : Fp32ModelPackages);

        // The WebGPU EP has no kernels for the transformer architectures: it returns an all-NaN
        // tensor instead of reporting a missing kernel, and the page would be upscaled as black.
        // It needs the fp32 copies of those models, which ship under the same names as the fp16
        // ones, so the fp32 files are renamed on extraction (see ModelFileNames) and both
        // precisions stay installed. Selecting between them is the engine's job, because whether
        // a model runs is only known by running it. Providers with fp16 support get fp16 only.
        if (useFp16 && backend == GpuBackend.WebGPU)
        {
            packages.AddRange(Fp32ModelPackages);
        }

        packages.Add(PageBreakDetectorPackage);
        return packages;
    }

    private string ModelPath => sharedConfig.Value.ResolvedModelsDirectory;

    public async Task DownloadModelsIfNecessary(CancellationToken cancellationToken)
    {
        if (!Directory.Exists(ModelPath))
        {
            fileSystem.CreateDirectory(ModelPath);
        }

        SweepStaleScratch(Path.GetTempPath());

        foreach (var package in GetModelPackages())
        {
            string markerPath = Path.Combine(ModelPath, $".verified_{package.ZipHash}");
            bool needsDownload = await ShouldDownloadPackage(
                package,
                markerPath,
                cancellationToken
            );

            if (needsDownload)
            {
                await DownloadAndExtractPackage(package, cancellationToken);
                // Verify all model file hashes immediately after download/extraction
                await VerifyPackageHashes(package, cancellationToken);
                await WriteMarkerAsync(markerPath, package, cancellationToken);
            }
        }
    }

    public async Task Upscale(
        string inputPath,
        string outputPath,
        UpscalerProfile profile,
        CancellationToken cancellationToken
    )
    {
        // Delegate to the overload without emitting progress
        await Upscale(
            inputPath,
            outputPath,
            profile,
            (IProgress<UpscaleProgress>?)null,
            (PageUpscaleSpoolContext?)null,
            cancellationToken
        );
    }

    public Task Upscale(
        string inputPath,
        string outputPath,
        UpscalerProfile profile,
        IProgress<UpscaleProgress>? progress,
        CancellationToken cancellationToken
    ) =>
        Upscale(
            inputPath,
            outputPath,
            profile,
            progress,
            (PageUpscaleSpoolContext?)null,
            cancellationToken
        );

    public async Task Upscale(
        string inputPath,
        string outputPath,
        UpscalerProfile profile,
        IProgress<UpscaleProgress>? progress,
        PageUpscaleSpoolContext? spoolContext,
        CancellationToken cancellationToken
    )
    {
        using IPreprocessedInput preprocessed = await PreprocessAsync(
            inputPath,
            profile,
            cancellationToken
        );
        await UpscalePreprocessedAsync(
            preprocessed,
            outputPath,
            profile,
            progress,
            spoolContext,
            cancellationToken
        );
    }

    public Task<IPreprocessedInput> PreprocessAsync(
        string inputPath,
        UpscalerProfile profile,
        CancellationToken cancellationToken
    ) =>
        // The configuration-driven path resolves the options from the shared config; the
        // override interface below applies caller-supplied options instead.
        PreprocessWithOptionsAsync(
            inputPath,
            ImagePreprocessingOptions.FromConfig(sharedConfig.Value),
            cancellationToken
        );

    public async Task<UpscaledChapterResult> UpscaleWithMetadataAsync(
        string inputPath,
        string outputPath,
        UpscalerProfile profile,
        ImagePreprocessingOptions preprocessingOptions,
        IProgress<UpscaleProgress>? progress,
        PageUpscaleSpoolContext? spoolContext,
        CancellationToken cancellationToken
    )
    {
        using IPreprocessedInput preprocessed = await PreprocessWithOptionsAsync(
            inputPath,
            preprocessingOptions,
            cancellationToken
        );
        // The override carries the grayscale threshold with its preprocessing settings: the
        // forced legacy colour-route repair must route pages under the threshold its analysis
        // ran with, not whatever the shared configuration holds now.
        return await UpscalePreprocessedWithMetadataCoreAsync(
            preprocessed,
            outputPath,
            profile,
            progress,
            spoolContext,
            cancellationToken,
            preprocessingOptions.GrayscaleDetectionThreshold
        );
    }

    private async Task<IPreprocessedInput> PreprocessWithOptionsAsync(
        string inputPath,
        ImagePreprocessingOptions preprocessingOptions,
        CancellationToken cancellationToken
    )
    {
        if (!File.Exists(inputPath))
        {
            throw new FileNotFoundException(localizer["Error_InputFileNotFound"], inputPath);
        }

        if (!ImagePreprocessingOptions.IsEnabled(preprocessingOptions))
        {
            return new PassThroughPreprocessedInput(inputPath);
        }

        logger.LogInformation(
            "Creating temporary preprocessed CBZ (max dimension: {MaxDimension}, conversion rules: {RuleCount}, smart downscale: {SmartDownscale}) for {InputPath}",
            preprocessingOptions.MaxDimension?.ToString() ?? "none",
            preprocessingOptions.FormatConversionRules.Count,
            preprocessingOptions.EnableSmartDownscale,
            inputPath
        );

        TempResizedCbz temp = await imageResizeService.CreatePreprocessedTempCbzAsync(
            inputPath,
            preprocessingOptions,
            cancellationToken
        );

        logger.LogInformation(
            "Using preprocessed temporary file for upscaling: {TempPath}",
            temp.FilePath
        );

        return new TempPreprocessedInput(temp);
    }

    public Task UpscalePreprocessedAsync(
        IPreprocessedInput preprocessed,
        string outputPath,
        UpscalerProfile profile,
        IProgress<UpscaleProgress>? progress,
        CancellationToken cancellationToken
    ) =>
        UpscalePreprocessedAsync(
            preprocessed,
            outputPath,
            profile,
            progress,
            (PageUpscaleSpoolContext?)null,
            cancellationToken
        );

    public Task UpscalePreprocessedAsync(
        IPreprocessedInput preprocessed,
        string outputPath,
        UpscalerProfile profile,
        IProgress<UpscaleProgress>? progress,
        PageUpscaleSpoolContext? spoolContext,
        CancellationToken cancellationToken
    ) =>
        // The metadata the run captures is for callers that persist it (the marker writer above
        // this level and IUpscalerWithMetadata consumers); this overload's contract is the archive,
        // so the result is dropped here.
        DiscardChapterResultAsync(
            UpscalePreprocessedWithMetadataAsync(
                preprocessed,
                outputPath,
                profile,
                progress,
                spoolContext,
                cancellationToken
            )
        );

    public async Task<UpscaledChapterResult> UpscaleWithMetadataAsync(
        string inputPath,
        string outputPath,
        UpscalerProfile profile,
        IProgress<UpscaleProgress>? progress,
        PageUpscaleSpoolContext? spoolContext,
        CancellationToken cancellationToken
    )
    {
        using IPreprocessedInput preprocessed = await PreprocessAsync(
            inputPath,
            profile,
            cancellationToken
        );
        return await UpscalePreprocessedWithMetadataAsync(
            preprocessed,
            outputPath,
            profile,
            progress,
            spoolContext,
            cancellationToken
        );
    }

    public Task<UpscaledChapterResult> UpscalePreprocessedWithMetadataAsync(
        IPreprocessedInput preprocessed,
        string outputPath,
        UpscalerProfile profile,
        IProgress<UpscaleProgress>? progress,
        PageUpscaleSpoolContext? spoolContext,
        CancellationToken cancellationToken
    ) =>
        // Configuration-driven path: no threshold override — the engine falls back to the
        // worker's own configuration, exactly as before the override interface existed.
        UpscalePreprocessedWithMetadataCoreAsync(
            preprocessed,
            outputPath,
            profile,
            progress,
            spoolContext,
            cancellationToken,
            null
        );

    private async Task<UpscaledChapterResult> UpscalePreprocessedWithMetadataCoreAsync(
        IPreprocessedInput preprocessed,
        string outputPath,
        UpscalerProfile profile,
        IProgress<UpscaleProgress>? progress,
        PageUpscaleSpoolContext? spoolContext,
        CancellationToken cancellationToken,
        double? grayscaleDetectionThreshold
    )
    {
        string inputPath = preprocessed.InputPath;

        string outputDirectory = Path.GetDirectoryName(outputPath)!;
        if (!Directory.Exists(outputDirectory))
        {
            fileSystem.CreateDirectory(outputDirectory);
        }

        string outputFilename = Path.GetFileNameWithoutExtension(outputPath);

        if (!outputPath.EndsWith(".cbz"))
        {
            throw new ArgumentException(localizer["Error_OutputPathMustBeCbz"], nameof(outputPath));
        }

        if (File.Exists(outputPath))
        {
            if (await metadataHandling.PagesEqualAsync(inputPath, outputPath))
            {
                logger.LogInformation(
                    "The target to upscale is seemingly already upscaled, so we will accept this as is.\n\n"
                        + "Tried to upscale \"{inputPath}\" with the target location {outputPath}.",
                    inputPath,
                    outputPath
                );
                // Nothing was upscaled in this run, so no page metadata was captured.
                return new UpscaledChapterResult(null);
            }

            // The existing output has different pages (or could not be verified as equal). Never
            // overwrite it here: the caller must stage the upscaled output to a new path and publish
            // it through the archive mutation boundary (backup/replace or preserve-and-stage).
            throw new IOException(
                $"Refusing to overwrite the existing differing output archive '{outputPath}'; stage the upscaled output to a new path and publish it through the archive mutation boundary."
            );
        }

        return await PerformUpscaling(
            inputPath,
            outputPath,
            outputDirectory,
            outputFilename,
            profile,
            progress,
            spoolContext,
            preprocessed.PageMetadata,
            cancellationToken,
            grayscaleDetectionThreshold
        );
    }

    private static async Task DiscardChapterResultAsync(Task<UpscaledChapterResult> upscale)
    {
        await upscale;
    }

    // Plain handle: references the caller's original path, which a concurrent library rename may
    // relocate, so it is deliberately NOT an IPrivatePreprocessedInput.
    private sealed class PassThroughPreprocessedInput(string inputPath) : IPreprocessedInput
    {
        public string InputPath { get; } = inputPath;

        public void Dispose() { }
    }

    // Owns a private temporary copy of the archive, so it stays stable while library paths move.
    private sealed class TempPreprocessedInput(TempResizedCbz temp) : IPrivatePreprocessedInput
    {
        public string InputPath => temp.FilePath;

        public IReadOnlyDictionary<string, PreprocessedPageMetadata>? PageMetadata =>
            temp.PageMetadata;

        public void Dispose() => temp.Dispose();
    }

    private async Task<UpscaledChapterResult> PerformUpscaling(
        string inputPath,
        string outputPath,
        string outputDirectory,
        string outputFilename,
        UpscalerProfile profile,
        IProgress<UpscaleProgress>? progress,
        PageUpscaleSpoolContext? spoolContext,
        IReadOnlyDictionary<string, PreprocessedPageMetadata>? pageMetadata,
        CancellationToken cancellationToken,
        double? grayscaleDetectionThreshold
    )
    {
        logger.LogInformation(
            "Upscaling {inputPath} to {outputPath} with {profile.Name}",
            inputPath,
            outputPath,
            profile.Name
        );

        var request = new UpscaleJobRequest
        {
            Id = Guid.NewGuid().ToString("N"),
            InputPath = inputPath,
            OutputFolder = outputDirectory,
            OutputFilename = outputFilename,
            Format = profile.CompressionFormat,
            Scale = profile.ScalingFactor,
            Quality = profile.Quality,
            SpoolContext = MergePageMetadata(spoolContext, pageMetadata),
            // Null keeps the engine on its own configuration; the preprocessing override carries
            // the caller's threshold so the run reproduces the settings it was given.
            GrayscaleDetectionThreshold = grayscaleDetectionThreshold,
        };

        try
        {
            TimeSpan scaledTimeout = await ComputeScaledTimeoutAsync(
                inputPath,
                pageMetadata,
                cancellationToken
            );

            UpscaleJobResult result = await workerClient.RunJobAsync(
                request,
                progress,
                cancellationToken,
                scaledTimeout
            );

            fileSystem.ApplyPermissions(outputPath);

            IReadOnlyList<PageUpscaleMetadata>? pages = result.Pages;
            List<PageUpscaleMetadata>? stamped = null;
            if (pages is not null)
            {
                // The engine captured every page's execution metadata. This process produced the
                // run, so stamp the server side on each page (the engine itself runs on both sides
                // of a distributed upscale and cannot know which), and write the full marker so the
                // archive carries the per-page detail, not just the profile.
                stamped =
                [
                    .. pages
                        .Select(page => page with { ExecutionSide = UpscaleExecutionSide.Server })
                        .OrderBy(page => page.PageIndex),
                ];
                await upscalerJsonHandlingService.WriteUpscalerJsonToChapterAsync(
                    outputPath,
                    profile,
                    stamped,
                    cancellationToken
                );
            }
            else
            {
                // No per-page metadata from this run (a single-image job shape or a producer that does
                // not capture it): keep the profile-only marker.
                await upscalerJsonHandlingService.WriteUpscalerJsonToChapterAsync(
                    outputPath,
                    profile,
                    cancellationToken
                );
            }

            logger.LogInformation(
                "Upscaling {inputPath} to {outputPath} with {profile.Name} completed",
                inputPath,
                outputPath,
                profile.Name
            );
            return new UpscaledChapterResult(stamped);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Upscaling {inputPath} to {outputPath} with {profile.Name} failed",
                inputPath,
                outputPath,
                profile.Name
            );
            throw;
        }
    }

    /// <summary>
    ///     Attaches the preprocessing metadata to the spool context the engine reads. Preprocessed
    ///     metadata wins over caller-supplied entries for the same page; a caller-supplied context is
    ///     otherwise kept as-is (the same instance when there is nothing to attach, so existing
    ///     identity/context tests keep observing the exact object they passed).
    /// </summary>
    private static PageUpscaleSpoolContext? MergePageMetadata(
        PageUpscaleSpoolContext? spoolContext,
        IReadOnlyDictionary<string, PreprocessedPageMetadata>? pageMetadata
    )
    {
        if (pageMetadata is null || pageMetadata.Count == 0)
        {
            return spoolContext;
        }

        if (spoolContext is null)
        {
            // Empty keys make the engine derive its path-keyed fallback identity, exactly as it does
            // for a context-free call.
            return new PageUpscaleSpoolContext("", "", PageMetadata: pageMetadata);
        }

        if (spoolContext.PageMetadata is null || spoolContext.PageMetadata.Count == 0)
        {
            return spoolContext with { PageMetadata = pageMetadata };
        }

        var merged = new Dictionary<string, PreprocessedPageMetadata>(
            spoolContext.PageMetadata,
            StringComparer.Ordinal
        );
        foreach (KeyValuePair<string, PreprocessedPageMetadata> pair in pageMetadata)
        {
            merged[PreprocessedPageMetadata.NormalizeEntryName(pair.Key)] = pair.Value;
        }

        return spoolContext with
        {
            PageMetadata = merged,
        };
    }

    /// <summary>
    /// Calculates the upscale timeout scaled by the size of the largest image in the CBZ.
    /// Used by both streaming and non-streaming execution paths.
    /// The base <see cref="UpscalerConfig.UpscaleTimeout"/> is treated as the per-million-pixel
    /// allowance, so larger images automatically receive proportionally more time.
    /// The timeout is never reduced below the base value.
    /// </summary>
    private async Task<TimeSpan> ComputeScaledTimeoutAsync(
        string cbzPath,
        IReadOnlyDictionary<string, PreprocessedPageMetadata>? pageMetadata,
        CancellationToken cancellationToken
    )
    {
        // Preprocessing already decoded every page, so its metadata carries the largest pixel count
        // without a second decode. Only trust it when it covers every image entry in the archive with
        // confident dimensions; otherwise fall back to the header-read scan.
        long maxPixels = TryGetMaxPixelCountFromMetadata(cbzPath, pageMetadata, cancellationToken)
            ?? await imageResizeService.GetMaxPixelCountFromCbzAsync(cbzPath, cancellationToken);

        if (maxPixels <= 0)
            return sharedConfig.Value.UpscaleTimeout;

        double scalingFactor = Math.Max(1.0, maxPixels / 1_000_000.0);
        // Saturating: maxPixels comes from a CBZ whose declared image sizes can be absurd (a
        // decompression bomb), and a raw TimeSpan multiplication would throw OverflowException, which
        // is neither a memory nor an IO failure and would be misclassified as a permanent per-page
        // failure.
        TimeSpan scaledTimeout = ScaledTimeout.Scale(
            sharedConfig.Value.UpscaleTimeout,
            scalingFactor
        );

        logger.LogDebug(
            "Scaled upscale timeout for {CbzPath}: {BaseTimeout} × {ScalingFactor:F2} = {ScaledTimeout} (max image: {MaxPixels} px)",
            cbzPath,
            sharedConfig.Value.UpscaleTimeout,
            scalingFactor,
            scaledTimeout,
            maxPixels
        );

        return scaledTimeout;
    }

    /// <summary>
    /// Computes the largest page's pixel count from preprocessing metadata, or null when the
    /// metadata does not confidently cover every supported image entry in <paramref name="cbzPath"/>
    /// (so the caller falls back to the header scan).
    /// </summary>
    private static long? TryGetMaxPixelCountFromMetadata(
        string cbzPath,
        IReadOnlyDictionary<string, PreprocessedPageMetadata>? pageMetadata,
        CancellationToken cancellationToken
    )
    {
        if (pageMetadata is null || pageMetadata.Count == 0)
        {
            return null;
        }

        // Normalize the keys once so lookups match the archive's zip entry names.
        var byEntry = new Dictionary<string, PreprocessedPageMetadata>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, PreprocessedPageMetadata> pair in pageMetadata)
        {
            byEntry[PreprocessedPageMetadata.NormalizeEntryName(pair.Key)] = pair.Value;
        }

        try
        {
            using ZipArchive archive = ZipFile.OpenRead(cbzPath);
            long maxPixels = 0;
            int imageEntries = 0;
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(entry.Name))
                {
                    continue;
                }

                if (!ImageConstants.IsSupportedImageExtension(Path.GetExtension(entry.Name)))
                {
                    continue;
                }

                imageEntries++;
                if (
                    !byEntry.TryGetValue(
                        PreprocessedPageMetadata.NormalizeEntryName(entry.FullName),
                        out PreprocessedPageMetadata? metadata
                    )
                    || metadata is null
                    || !metadata.HasConfidence
                    || metadata.IsGrayscale is null
                    || metadata.Width <= 0
                    || metadata.Height <= 0
                )
                {
                    return null;
                }

                maxPixels = Math.Max(maxPixels, metadata.PixelCount);
            }

            return imageEntries > 0 && maxPixels > 0 ? maxPixels : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// Downloads the model packages. The timeout bounds the whole transfer, not the silence on the
    /// socket: the largest package is a couple of gigabytes, which a slow link needs well over an hour
    /// for, and a first run that hit the old one-hour cap could never finish booting. A stalled
    /// connection is therefore bounded by that cap and by the per-attempt retry, not by a shorter
    /// idle timer.
    /// </summary>
    private static readonly HttpClient SharedHttpClient = new() { Timeout = TimeSpan.FromHours(6) };

    /// <summary>Attempts per package before the failure is surfaced (the first attempt included).</summary>
    private const int DownloadAttempts = 4;

    /// <summary>
    /// The largest package this will accept. The largest real one is a couple of gigabytes; anything
    /// past this is not one of ours, and a hostile or broken endpoint must not be able to fill the
    /// temp volume before the hash check rejects the result.
    /// </summary>
    private const long MaxPackageBytes = 4L * 1024 * 1024 * 1024;

    /// <summary>
    /// Marker content format that records a size/mtime fingerprint per model file. A marker written
    /// by a build before this format holds only the bare zip hash; it is treated as stale, so the
    /// package is re-verified once and the marker rewritten in the fingerprint format.
    /// </summary>
    private const string MarkerFormatVersion = "v2";

    /// <summary>The per-file change signal stored in a verification marker.</summary>
    private readonly record struct PackageFileFingerprint(
        string FileName,
        long Length,
        long LastWriteUtcTicks
    );

    internal async Task<bool> ShouldDownloadPackage(
        ModelPackage package,
        string markerPath,
        CancellationToken cancellationToken
    )
    {
        foreach (var (fileName, _) in package.ExpectedFileHashes)
        {
            string filePath = Path.Combine(
                ModelPath,
                ModelFileNames.Resolve(fileName, package.PrecisionSuffix)
            );
            if (!File.Exists(filePath))
            {
                logger.LogInformation(
                    "Model file {fileName} not found, download required",
                    ModelFileNames.Resolve(fileName, package.PrecisionSuffix)
                );
                return true;
            }

            var fileInfo = new FileInfo(filePath);
            if (fileInfo.Length == 0)
            {
                logger.LogWarning(
                    "Model file {fileName} is empty, download required",
                    ModelFileNames.Resolve(fileName, package.PrecisionSuffix)
                );
                return true;
            }
        }

        // The marker only means "these files were verified once". It must not be trusted blindly,
        // because a model can be corrupted, truncated or swapped *after* that first verification,
        // and a corrupt model loads and renders garbage instead of failing. The marker records each
        // file's size and last-write time: when they still match, the bytes are the ones that were
        // hashed and the multi-gigabyte SHA-256 pass is skipped; when any of them moved, every file
        // is re-hashed before the package is trusted again. A change that preserves both size and
        // mtime (e.g. deliberate mtime spoofing) is the documented residual trust boundary.
        if (File.Exists(markerPath))
        {
            Dictionary<string, PackageFileFingerprint>? recorded = await TryReadMarkerAsync(
                markerPath,
                cancellationToken
            );
            if (recorded != null && MarkerMatchesFiles(recorded, package))
            {
                return false;
            }

            logger.LogInformation(
                "Model package {ZipUrl} changed since it was last verified, re-checking integrity",
                package.ZipUrl
            );
        }
        else
        {
            logger.LogInformation(
                "Verifying file integrity for existing model package {ZipUrl}...",
                package.ZipUrl
            );
        }

        try
        {
            await VerifyPackageHashes(package, cancellationToken);
            await WriteMarkerAsync(markerPath, package, cancellationToken);
            return false;
        }
        catch (OperationCanceledException)
        {
            // A cancelled verification is not a failed one. Reporting "re-download required" would
            // swallow the cancellation and start a fresh multi-gigabyte download during shutdown —
            // its sibling WriteMarkerAsync already lets it through, and so does the caller.
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Model files for package {ZipUrl} failed integrity verification, re-download required",
                package.ZipUrl
            );
            return true;
        }
    }

    private async Task<Dictionary<string, PackageFileFingerprint>?> TryReadMarkerAsync(
        string markerPath,
        CancellationToken cancellationToken
    )
    {
        try
        {
            string content = await File.ReadAllTextAsync(markerPath, cancellationToken);
            return ParseMarker(content);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(
                ex,
                "Could not read package verification marker {MarkerPath}; re-verifying",
                markerPath
            );
            return null;
        }
    }

    private static Dictionary<string, PackageFileFingerprint>? ParseMarker(string content)
    {
        string[] lines = content.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0 || lines[0].Trim() != MarkerFormatVersion)
        {
            return null;
        }

        var fingerprints = new Dictionary<string, PackageFileFingerprint>(StringComparer.Ordinal);
        for (int i = 1; i < lines.Length; i++)
        {
            string[] parts = lines[i].TrimEnd('\r').Split('\t');
            if (
                parts.Length != 3
                || !long.TryParse(parts[0], out long length)
                || !long.TryParse(parts[1], out long ticks)
            )
            {
                return null;
            }

            fingerprints[parts[2]] = new PackageFileFingerprint(parts[2], length, ticks);
        }

        return fingerprints;
    }

    private bool MarkerMatchesFiles(
        IReadOnlyDictionary<string, PackageFileFingerprint> recorded,
        ModelPackage package
    )
    {
        HashSet<string> expected = package
            .ExpectedFileHashes.Keys.Select(name =>
                ModelFileNames.Resolve(name, package.PrecisionSuffix)
            )
            .ToHashSet(StringComparer.Ordinal);

        if (!expected.SetEquals(recorded.Keys))
        {
            return false;
        }

        foreach (string name in expected)
        {
            var info = new FileInfo(Path.Combine(ModelPath, name));
            if (
                recorded[name].Length != info.Length
                || recorded[name].LastWriteUtcTicks != info.LastWriteTimeUtc.Ticks
            )
            {
                return false;
            }
        }

        return true;
    }

    private string BuildMarker(ModelPackage package)
    {
        IEnumerable<string> lines = package
            .ExpectedFileHashes.Keys.Select(name =>
                ModelFileNames.Resolve(name, package.PrecisionSuffix)
            )
            .OrderBy(name => name, StringComparer.Ordinal)
            .Select(name =>
            {
                var info = new FileInfo(Path.Combine(ModelPath, name));
                return $"{info.Length}\t{info.LastWriteTimeUtc.Ticks}\t{name}";
            });

        return MarkerFormatVersion + "\n" + string.Join('\n', lines) + "\n";
    }

    private async Task WriteMarkerAsync(
        string markerPath,
        ModelPackage package,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await File.WriteAllTextAsync(markerPath, BuildMarker(package), cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Shutdown, not a marker problem: swallowing it here would make the caller treat a
            // cancelled run as a completed one. TryReadMarkerAsync propagates it for the same reason.
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to write package verification marker {MarkerPath}",
                markerPath
            );
        }
    }

    /// <summary>
    /// Age at which staging and extraction scratch counts as abandoned. A live download,
    /// extraction or preprocessing owns its own uniquely named scratch for minutes to hours; a day
    /// is far past that, so this only ever reclaims corpses — a run that died between creating the
    /// scratch and its <c>finally</c> cleanup (a crash, a kill) is reclaimed by nothing else, and a
    /// models or temp directory that survives many such runs collects multi-GB leftovers.
    /// </summary>
    private static readonly TimeSpan StaleDownloadScratchAge = TimeSpan.FromHours(24);

    /// <summary>
    /// Removes abandoned scratch this upscaler owns. In the models directory: download staging
    /// (<c>model_pkg_*.zip.tmp</c>), extraction scratch (<c>.extract-*</c>) and the device-memory
    /// profile's write scratch. In the system temp directory (<paramref name="tempRoot"/>): the
    /// preprocessing archives and extraction directories, which only their own disposal or
    /// <c>finally</c> removes. Nothing deletes any of them on the normal path if a hard kill skips
    /// that, and the engine identity's fingerprint only ignores the model ones. Per-entry failures
    /// are swallowed: a locked or unreadable entry is skipped this run, and the sweep as a whole must
    /// never stop a startup.
    /// </summary>
    internal void SweepStaleScratch(string tempRoot)
    {
        try
        {
            DateTime cutoff = DateTime.UtcNow - StaleDownloadScratchAge;

            foreach (string tmp in Directory.EnumerateFiles(ModelPath, "model_pkg_*.zip.tmp"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(tmp) < cutoff)
                    {
                        File.Delete(tmp);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }

            foreach (string scratch in Directory.EnumerateDirectories(ModelPath, ".extract-*"))
            {
                try
                {
                    if (Directory.GetLastWriteTimeUtc(scratch) < cutoff)
                    {
                        Directory.Delete(scratch, recursive: true);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }

            DeviceMemoryProfileStore.DeleteStaleTemps(ModelPath, logger, StaleDownloadScratchAge);
            ImageResizeService.DeleteStalePreprocessScratch(
                tempRoot,
                logger,
                StaleDownloadScratchAge
            );
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to sweep stale scratch from the models directory {ModelPath}",
                ModelPath
            );
        }
    }

    private async Task DownloadAndExtractPackage(
        ModelPackage package,
        CancellationToken cancellationToken
    )
    {
        // Retried, because a first run downloads 0.5-2 GB per package and a single reset mid-body used
        // to propagate out of DownloadModelsIfNecessary and abort startup entirely — the app never
        // booted until the whole transfer restarted by hand. The packages are served as one whole-file
        // response, so there is nothing to resume against: each attempt restarts from the beginning,
        // which is why the backoff is short and bounded rather than long.
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await DownloadAndExtractOnceAsync(package, cancellationToken);
                return;
            }
            catch (Exception ex)
                when (attempt < DownloadAttempts
                    && !cancellationToken.IsCancellationRequested
                    // The shared client's own timeout must be retried: .NET surfaces an
                    // HttpClient.Timeout expiry as a TaskCanceledException wrapping a TimeoutException,
                    // and both are OperationCanceledException, which this filter would otherwise
                    // exclude wholesale — so the one bounded-by-retry failure the download policy
                    // documents was never retried at all, and a single stalled attempt failed the
                    // package (and, from DownloadModelsIfNecessary, the whole startup). A real caller
                    // cancellation never wraps a TimeoutException, so it still propagates untouched.
                    && (
                        ex is not OperationCanceledException
                        || ex is OperationCanceledException { InnerException: TimeoutException }
                    )
                    // Verification failures and 4xx answers will repeat verbatim on the next attempt.
                    // Retrying them restarts a 0.5-2 GB transfer (nothing resumes) only to end in the
                    // same failure that was going to be reported immediately.
                    && ex is not ModelDownloadRejectedException
                    && !IsDeterministicHttpFailure(ex)
                )
            {
                TimeSpan delay = TimeSpan.FromSeconds(1 << attempt);
                logger.LogWarning(
                    ex,
                    "Downloading {zipUrl} failed (attempt {Attempt}/{Attempts}); retrying in {Delay}s",
                    package.ZipUrl,
                    attempt,
                    DownloadAttempts,
                    delay.TotalSeconds
                );
                await Task.Delay(delay, cancellationToken);
            }
        }
    }

    private async Task DownloadAndExtractOnceAsync(
        ModelPackage package,
        CancellationToken cancellationToken
    )
    {
        using var sha256 = SHA256.Create();

        logger.LogInformation("Downloading {zipUrl}", package.ZipUrl);
        using HttpResponseMessage response = await SharedHttpClient.GetAsync(
            package.ZipUrl,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken
        );
        response.EnsureSuccessStatusCode();

        string tempZip = Path.Combine(ModelPath, $"model_pkg_{Guid.NewGuid():N}.zip.tmp");
        try
        {
            await using (var fileStream = File.Create(tempZip))
            await using (
                var contentStream = await response.Content.ReadAsStreamAsync(cancellationToken)
            )
            {
                // Content-Length is checked when the server sends one, but it is not trusted as the
                // only bound: the stream is capped as it is written too, so a chunked or lying
                // response cannot fill the temp volume before the hash check would have rejected it.
                if (
                    response.Content.Headers.ContentLength is long declared
                    && declared > MaxPackageBytes
                )
                {
                    throw new ModelDownloadRejectedException(
                        localizer[
                            "Error_PackageTooLarge",
                            package.ZipUrl,
                            MaxPackageBytes,
                            declared
                        ]
                    );
                }

                byte[] buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await contentStream.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    total += read;
                    if (total > MaxPackageBytes)
                    {
                        throw new ModelDownloadRejectedException(
                            localizer[
                                "Error_PackageTooLarge",
                                package.ZipUrl,
                                MaxPackageBytes,
                                total
                            ]
                        );
                    }

                    await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
            }

            // verify the zip hash
            await using (var fileStream = File.OpenRead(tempZip))
            {
                byte[] hash = await sha256.ComputeHashAsync(fileStream, cancellationToken);
                string hashString = Convert.ToHexStringLower(hash);
                if (hashString != package.ZipHash)
                {
                    throw new ModelDownloadRejectedException(
                        localizer[
                            "Error_ZipHashMismatch",
                            package.ZipUrl,
                            package.ZipHash,
                            hashString
                        ]
                    );
                }
            }

            ModelPackageExtractor.Extract(tempZip, ModelPath, package.PrecisionSuffix);

            logger.LogInformation("Successfully downloaded and extracted {zipUrl}", package.ZipUrl);
        }
        finally
        {
            try
            {
                if (File.Exists(tempZip))
                {
                    File.Delete(tempZip);
                }
            }
            catch { }
        }
    }

    private async Task VerifyPackageHashes(
        ModelPackage package,
        CancellationToken cancellationToken
    )
    {
        using var sha256 = SHA256.Create();

        foreach (var (fileName, expectedHash) in package.ExpectedFileHashes)
        {
            string filePath = Path.Combine(
                ModelPath,
                ModelFileNames.Resolve(fileName, package.PrecisionSuffix)
            );
            if (!File.Exists(filePath))
            {
                throw new FileNotFoundException(
                    localizer[
                        "Error_ModelFileNotFound",
                        ModelFileNames.Resolve(fileName, package.PrecisionSuffix)
                    ],
                    filePath
                );
            }

            await using FileStream stream = File.OpenRead(filePath);
            byte[] hash = await sha256.ComputeHashAsync(stream, cancellationToken);
            string hashString = Convert.ToHexStringLower(hash);
            if (hashString != expectedHash)
            {
                throw new ModelDownloadRejectedException(
                    localizer[
                        "Error_ModelHashMismatch",
                        ModelFileNames.Resolve(fileName, package.PrecisionSuffix),
                        expectedHash,
                        hashString
                    ]
                );
            }
        }

        logger.LogInformation(
            "All model files verified successfully for package {ZipUrl}",
            package.ZipUrl
        );
    }

    /// <summary>
    /// True for a response the server will answer the same way next time: a package it does not
    /// serve, or a request it will keep rejecting. A transport error or a 5xx is left to the retry
    /// loop, which is what it exists for.
    /// <para>
    /// <see cref="HttpStatusCode.RequestTimeout"/> (408) and <see cref="HttpStatusCode
    /// .TooManyRequests"/> (429) sit inside the 4xx range but are not deterministic: a busy origin
    /// returns them to say "come back", and GitHub does under load. Classified as deterministic they
    /// aborted the package on the first rate-limit — and, from
    /// <c>DownloadModelsIfNecessary</c>, the whole startup — instead of retrying like a 5xx.
    /// </para>
    /// </summary>
    internal static bool IsDeterministicHttpFailure(Exception ex) =>
        ex is HttpRequestException http
        && http.StatusCode is >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError
        && http.StatusCode is not (HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests);
}

/// <summary>
/// A download that was rejected on its own terms rather than failing: a package the server does not
/// serve, a body larger than the declared cap, or content that does not match the pinned hash.
/// <para>
/// These repeat verbatim, so <see cref="MangaJaNaiUpscaler"/>'s retry loop lets them through instead
/// of restarting a 0.5-2 GB transfer (nothing can be resumed) three more times to report the same
/// failure. Everything else — a reset connection, a truncated body, a 5xx — is still retried.
/// </para>
/// </summary>
public sealed class ModelDownloadRejectedException : Exception
{
    public ModelDownloadRejectedException(string message)
        : base(message) { }

    public ModelDownloadRejectedException(string message, Exception innerException)
        : base(message, innerException) { }
}
