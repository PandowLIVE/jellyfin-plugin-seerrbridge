using System;
using System.Collections.Generic;
using System.Globalization;

namespace Jellyfin.Plugin.SeerrBridge.Services;

/// <summary>
/// Server-side messages shown to users (toasts, errors), in English and French.
/// The web client sends the user's Jellyfin display language in the X-SeerrBridge-Lang header.
/// To add a language, add a dictionary with the same keys; missing keys fall back to English.
/// </summary>
public static class Texts
{
    private static readonly Dictionary<string, Dictionary<string, string>> Languages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["en"] = new()
        {
            ["not_configured"] = "Seerr Bridge is not configured yet (Dashboard → Plugins → Seerr Bridge).",
            ["seerr_unreachable"] = "Seerr is unreachable: {0}",
            ["seerr_bad_key"] = "Seerr rejected the API key. Check the plugin settings.",
            ["seerr_error"] = "Seerr returned {0} {1}",
            ["not_linked"] = "Your Jellyfin account is not linked to Seerr. Sign in to Seerr once with your Jellyfin account, or ask an admin to import you.",
            ["not_linked_short"] = "Your Jellyfin account is not linked to Seerr.",
            ["invalid_media"] = "Invalid media.",
            ["user_action_required"] = "Downloads must be started manually by a user.",
            ["no_arr"] = "No {0} server is configured in Seerr.",
            ["season_not_found"] = "Season {0} doesn't exist.",
            ["all_requested"] = "Every season is already available or requested.",
            ["no_space"] = "Not enough storage: {0:0} GB free, ~{1:0} GB needed (+{2:0} GB kept in reserve).",
            ["space_unknown"] = "Download blocked: free disk space could not be verified.",
            ["what_movie"] = "Movie",
            ["what_season"] = "Season {0}",
            ["what_seasons"] = "Seasons {0}",
            ["requested_approved"] = "{0} requested in {1} — download starting.",
            ["requested_pending"] = "{0} requested — waiting for approval.",
            ["season_removed"] = "Season {0} removed from your request.",
            ["only_own_seasons"] = "You can only delete seasons you requested yourself. Season {0} isn't one of them.",
            ["not_in_sonarr"] = "This series isn't in Sonarr yet, so there's nothing to delete. Try again in a minute.",
            ["season_deleted"] = "Season {0} deleted: {1} file(s), {2:0.#} GB freed.",
            ["season_deleted_dl"] = "Season {0} deleted: {1} file(s), {2:0.#} GB freed, {3} download(s) cancelled.",
            ["arr_gone"] = "The {0} server for this title is no longer configured in Seerr.",
            ["arr_no_key"] = "Seerr has no API key for this {0} server.",
            ["arr_unreachable"] = "{0} is unreachable from the Jellyfin server ({1}). It must be reachable at the address configured in Seerr.",
            ["arr_error"] = "{0} returned {1} for {2}.",
            ["language_unknown"] = "{0} doesn't know the language \"{1}\". Pick another download language in the plugin settings.",
            ["language_failed"] = "Couldn't set up the download language profile in {0}. Check the Jellyfin log.",
            ["not_own_request"] = "You can only delete your own requests.",
            ["request_not_found"] = "This request doesn't exist anymore.",
            ["request_cancelled"] = "Request for “{0}” cancelled.",
            ["shared_movie"] = "Other people requested “{0}” too, so it can't be deleted.",
            ["shared_series"] = "Other people requested seasons of “{0}” too, so the series can't be deleted. You can still delete your own seasons from the Seasons list.",
            ["media_deleted"] = "“{0}” deleted: {1:0.#} GB freed.",
            ["media_deleted_dl"] = "“{0}” deleted: {1:0.#} GB freed, {2} download(s) cancelled.",
            ["media_removed"] = "“{0}” removed from your requests.",
            ["picked_for_you"] = "Picked for you",
            ["because_watched"] = "Because you liked “{0}”",
            ["because_requested"] = "Because you requested “{0}”",
            ["top_genre_for_you"] = "{0} picked for you",
        },
        ["fr"] = new()
        {
            ["not_configured"] = "Seerr Bridge n'est pas encore configuré (Tableau de bord → Extensions → Seerr Bridge).",
            ["seerr_unreachable"] = "Seerr est injoignable : {0}",
            ["seerr_bad_key"] = "Seerr a refusé la clé API. Vérifiez les paramètres de l'extension.",
            ["seerr_error"] = "Seerr a répondu {0} {1}",
            ["not_linked"] = "Votre compte Jellyfin n'est pas lié à Seerr. Connectez-vous une fois à Seerr avec votre compte Jellyfin, ou demandez à un administrateur de vous importer.",
            ["not_linked_short"] = "Votre compte Jellyfin n'est pas lié à Seerr.",
            ["invalid_media"] = "Média invalide.",
            ["user_action_required"] = "Les téléchargements doivent être lancés manuellement par un utilisateur.",
            ["no_arr"] = "Aucun serveur {0} n'est configuré dans Seerr.",
            ["season_not_found"] = "La saison {0} n'existe pas.",
            ["all_requested"] = "Toutes les saisons sont déjà disponibles ou demandées.",
            ["no_space"] = "Espace insuffisant : {0:0} Go libres, ~{1:0} Go nécessaires (+{2:0} Go gardés en réserve).",
            ["space_unknown"] = "Téléchargement bloqué : impossible de vérifier l'espace disque libre.",
            ["what_movie"] = "le film",
            ["what_season"] = "la saison {0}",
            ["what_seasons"] = "les saisons {0}",
            ["requested_approved"] = "Demande envoyée pour {0} en {1} — le téléchargement commence.",
            ["requested_pending"] = "Demande envoyée pour {0} — en attente de validation.",
            ["season_removed"] = "Saison {0} retirée de votre demande.",
            ["only_own_seasons"] = "Vous ne pouvez supprimer que les saisons que vous avez demandées vous-même. La saison {0} n'en fait pas partie.",
            ["not_in_sonarr"] = "Cette série n'est pas encore dans Sonarr, il n'y a donc rien à supprimer. Réessayez dans une minute.",
            ["season_deleted"] = "Saison {0} supprimée : {1} fichier(s), {2:0.#} Go libérés.",
            ["season_deleted_dl"] = "Saison {0} supprimée : {1} fichier(s), {2:0.#} Go libérés, {3} téléchargement(s) annulé(s).",
            ["arr_gone"] = "Le serveur {0} de ce titre n'est plus configuré dans Seerr.",
            ["arr_no_key"] = "Seerr n'a pas de clé API pour ce serveur {0}.",
            ["arr_unreachable"] = "{0} est injoignable depuis le serveur Jellyfin ({1}). Il doit être accessible à l'adresse configurée dans Seerr.",
            ["arr_error"] = "{0} a répondu {1} pour {2}.",
            ["language_unknown"] = "{0} ne connaît pas la langue « {1} ». Choisissez une autre langue de téléchargement dans les paramètres de l'extension.",
            ["language_failed"] = "Impossible de préparer le profil de langue de téléchargement dans {0}. Consultez le journal de Jellyfin.",
            ["not_own_request"] = "Vous ne pouvez supprimer que vos propres demandes.",
            ["request_not_found"] = "Cette demande n'existe plus.",
            ["request_cancelled"] = "Demande pour « {0} » annulée.",
            ["shared_movie"] = "D'autres personnes ont aussi demandé « {0} », il ne peut donc pas être supprimé.",
            ["shared_series"] = "D'autres personnes ont aussi demandé des saisons de « {0} », la série ne peut donc pas être supprimée. Vous pouvez toujours supprimer vos propres saisons depuis la liste des saisons.",
            ["media_deleted"] = "« {0} » supprimé : {1:0.#} Go libérés.",
            ["media_deleted_dl"] = "« {0} » supprimé : {1:0.#} Go libérés, {2} téléchargement(s) annulé(s).",
            ["media_removed"] = "« {0} » retiré de vos demandes.",
            ["picked_for_you"] = "Sélectionné pour vous",
            ["because_watched"] = "Parce que vous avez aimé « {0} »",
            ["because_requested"] = "Parce que vous avez demandé « {0} »",
            ["top_genre_for_you"] = "{0} pour vous",
        },
    };

    /// <summary>Two-letter language we have texts for ("fr", "en"); English by default.</summary>
    public static string Pick(string? lang)
    {
        var two = (lang ?? string.Empty).Split('-', '_')[0].Trim();
        return Languages.ContainsKey(two) ? two.ToLowerInvariant() : "en";
    }

    public static string Get(string? lang, string key, params object?[] args)
    {
        var code = Pick(lang);
        var format = Languages[code].TryGetValue(key, out var f) ? f : Languages["en"].TryGetValue(key, out var e) ? e : key;
        CultureInfo culture;
        try
        {
            culture = CultureInfo.GetCultureInfo(code);
        }
        catch (CultureNotFoundException)
        {
            culture = CultureInfo.InvariantCulture;
        }

        return args.Length == 0 ? format : string.Format(culture, format, args);
    }
}
