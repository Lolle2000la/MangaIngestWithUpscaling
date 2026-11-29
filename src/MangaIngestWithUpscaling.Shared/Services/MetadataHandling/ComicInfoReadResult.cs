namespace MangaIngestWithUpscaling.Shared.Services.MetadataHandling;

/// <summary>
/// The result of reading ComicInfo metadata: the parsed values together with whether the source
/// actually carried a ComicInfo.xml. The metadata alone cannot tell the two apart, because an archive
/// with no entry and one whose &lt;Series&gt; is blank both yield an empty
/// <see cref="ExtractedMetadata.Series"/>.
/// </summary>
/// <param name="HasComicInfo">
/// True when a ComicInfo.xml entry (or the ComicInfo.xml file itself) was found.
/// </param>
/// <param name="Metadata">The parsed metadata, empty when nothing was found or it held no values.</param>
public readonly record struct ComicInfoReadResult(bool HasComicInfo, ExtractedMetadata Metadata);
