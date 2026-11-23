# Moteur de recommandation et assistant

Tout vit dans `Divertiflix.Domain.Recommendations` : du C# pur, sans base de données ni service externe.

## Signaux du profil

| Signal | Poids |
| --- | --- |
| Lecture terminée (>= 80 %) | +1,0 |
| Lecture entamée (30 à 80 %) | +0,4 |
| Entre les deux | +0,1 |
| Abandon (< 10 %) | -0,3 |
| Pouce haut | +1,5 |
| Pouce bas | -2,0 |
| Ajout à la liste | +0,6 |

Les signaux s'estompent avec une demi-vie de 60 jours.

## Score d'un titre

Combinaison pondérée : contenu 0,62 (vecteurs TF-IDF creux sur genres, mots-clés, époque et type), filtrage collaboratif item-item 0,14,
tendance 0,12 (profils distincts récents), fraîcheur 0,07, note 0,05. Sans communauté (aucun autre profil n'a de signal comparable) le
contenu prend le relais : 0,76 / 0,12 / 0,07 / 0,05 sur contenu, tendance, fraîcheur, note. Sans historique (démarrage à froid) : 0,55 / 0,25 / 0,20
sur tendance, fraîcheur, note. La sélection finale applique **MMR** (λ = 0,72) pour éviter dix titres identiques, et un emplacement
d'exploration déterministe (stable sur une journée) qui propose un titre hors des habitudes.

## Raisons expliquables

Chaque recommandation porte la raison réelle de son calcul : « parce que vous avez regardé X », « vous aimez le genre Y »,
« tendance chez Divertiflix », « ajout récent », « apprécié par des profils proches », « pour élargir vos horizons ». Le client ne fait que
les mettre en mots, il n'en invente jamais. L'indice d'affinité (%) est une transformation de la proximité de contenu entre le titre et le goût
du profil : il ne dépend pas du classement des autres titres, et n'est affiché qu'à partir de 60 %.

La fiche d'un titre n'a pas besoin du classement complet : `RecommendationEngine.ScoreOne` note ce seul titre (score, raison, pourcentage)
avec les mêmes calculs que `Recommend`, sans re-classement MMR ni place d'exploration. Son coût ne dépend pas de la taille du catalogue
(moins d'une milliseconde sur 3 000 titres, contre plusieurs secondes pour un classement de 200 titres). Un titre déjà vu, en cours ou
rejeté n'est jamais recommandé : sa fiche reste sans raison.

## Assistant

Analyseur à règles (`QueryParser`) au-dessus du moteur : genres, ambiances, durée (« moins de 90 minutes », « 1h30 max », « court »), époque
(« années 80 », « récent »), type (« film », « série », « livre audio »), exclusions (« sans gore »), « comme X ». Les négations sont lues
avant les contraintes qu'elles retournent : « pas trop long » plafonne la durée juste sous le seuil du « long » (et non l'inverse), « pas trop
court » fixe un plancher, « pas récent » et « pas classique » prennent l'époque opposée, et « pas de série » ou « no movies » gardent les autres
types. « Pas de court métrage » est un plancher de durée, pas la négation du type film. Une négation de type ne vaut que si elle termine la
proposition (ponctuation, « mais », « plutôt », « un ») : « pas de film d'horreur » exclut le genre, pas les films, et « pas de série, plutôt
un documentaire » demande le documentaire. Une négation de genre ou d'ambiance s'arrête au même endroit (« pas de gore, plutôt une comédie »).
Ce qui suit une négation de durée ou d'époque, jusqu'à un mot d'arrêt, est du bavardage et non un critère (« pas trop long hein ») : un mot
libre inconnu viderait la réponse. Les bornes de durée et d'époque se combinent, la plus stricte l'emporte (« un classique pas trop récent »
reste avant 2000), et une puce n'annonce qu'une borne réellement appliquée. En anglais, « show » est une série comme nom (« a show »,
« some shows »), pas comme verbe (« show me something funny »), et « tv show » désigne toujours une série.

Si aucun titre ne respecte tous les critères, l'assistant assouplit durée et époque et le dit ; les raisons des cartes n'affichent alors plus
ces critères levés, seulement ce que le titre respecte vraiment. Un « comme X » inconnu est avoué. Aucune conversation n'est conservée : la
réponse est calculée à chaque message.

## Modèle de langage (optionnel)

Sans réglage, l'assistant fonctionne comme décrit ci-dessus. Avec `Assistant:Llm` (variables `Assistant__Llm__Provider`, `__Url`, `__Model`,
`__ApiKey`), un modèle de langage s'ajoute à l'analyseur, dans `AssistantBrain` :

- **Il comprend, il ne choisit pas.** Le modèle traduit l'envie floue (« un truc qui fait peur mais pas trop », « pour me détendre ») et la
  suite de la conversation (« en fait plutôt des robots ») en genres, ambiances, évitements et titre de référence. Les titres viennent toujours
  du moteur, avec le goût du profil : aucune hallucination de titre possible.
- **Vocabulaire fermé.** Avec Ollama, la sortie est contrainte par un schéma JSON dont les valeurs sont des énumérations tirées du catalogue
  (décodage contraint) ; avec Claude, la sortie est validée. Toute valeur hors catalogue est jetée, et un critère à la fois voulu et évité est
  traité comme évité.
- **Fusion.** Les règles gardent durées, époques, types et négations explicites (précises sur les nombres) ; le modèle ajoute les genres et
  ambiances déduits. Le modèle n'est pas consulté pour « surprends-moi » ni pour un « comme X » déjà reconnu.
- **Conversation.** Le portail renvoie les 4 dernières demandes avec la nouvelle (`history`). Rien n'est conservé côté serveur.
- **Panne.** Délai dépassé ou serveur absent : réponse par les règles seules, et le modèle n'est réessayé qu'après une minute (disjoncteur).
  Les réponses du modèle sont mises en cache 30 minutes (même demande, même conversation, même catalogue).
- **Affichage.** La réponse porte `message` (phrase du modèle, seulement s'il y a des titres) et `model` ; le panneau affiche « Compris par
  qwen2.5:3b », les critères compris en puces et l'étape « le modèle de langage » dans « Consulté ».

Déploiement retenu : VM `ollama` (Proxmox 114, 12 vCPU, 16 Go, Debian 12), Ollama 0.40, `qwen2.5:3b` (environ 7 s par demande sur CPU
sans AVX2, moins avec un cache chaud), port 11434 ouvert seulement à l'API et au réseau de gestion. `install-serveur.sh` :
`ASSISTANT_LLM_URL=http://192.168.8.168:11434`. Pour Claude : `ASSISTANT_LLM_API_KEY` et `ASSISTANT_LLM_MODEL` (la demande sort alors du réseau).

## Évaluation

Voir [evaluation-movielens.md](evaluation-movielens.md), produite par `dotnet run --project tools/recsys-eval -- --out docs/evaluation-movielens.md`.
