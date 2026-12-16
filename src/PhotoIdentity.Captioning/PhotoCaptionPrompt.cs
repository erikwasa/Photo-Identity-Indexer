namespace PhotoIdentity.Captioning;

public static class PhotoCaptionPrompt
{
    public static string VersionFor(string language) =>
        PhotoCaptionLanguages.Normalize(language) == PhotoCaptionLanguages.Swedish
            ? "wi-0128-neutral-visible-caption-sv-v1"
            : "wi-0128-neutral-visible-caption-en-v1";

    public static string TextFor(string language) =>
        PhotoCaptionLanguages.Normalize(language) == PhotoCaptionLanguages.Swedish
            ? "Beskriv det här privata familjefotot. Skriv exakt en kort neutral mening på högst 20 ord på svenska som endast beskriver direkt synliga personer, föremål, miljö och handlingar. Identifiera eller gissa inte namn, relationer, ålder, yrke, nationalitet eller känslor. Ange eller härled inte exakta platser, datum, årtal, helgdagar, händelser, ceremonier, firanden eller tillfällen. Härled inte händelsetyp som bröllop, födelsedag, konsert, fest, examen eller festival. Om något är osäkert, utelämna det. Returnera endast meningen."
            : "Caption this private family photo. Write exactly one short neutral sentence of at most 20 words describing only directly visible people, objects, setting, and actions. Do not identify or guess any person's name, relationship, age, occupation, nationality, or emotion. Do not name or infer exact locations, dates, years, holidays, events, ceremonies, celebrations, or occasions. Do not infer an event type such as wedding, birthday, concert, party, graduation, or festival. If something is uncertain, omit it. Return only the sentence.";
}
