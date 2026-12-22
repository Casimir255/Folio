using System.Text.RegularExpressions;

namespace Folio.Web.Services;

public static partial class SpeechRules
{
    private const string TitleRe = "Mr|Mrs|Ms|Miss|Mx|Mister|Dr|Doctor|Prof|Professor|Sir|Lady|Lord|Dame|Madam|Madame|Mademoiselle|Monsieur|Señor|Señora|Don|Herr|Frau|" +
        "Captain|Colonel|Major|General|Admiral|Commander|Sergeant|Lieutenant|Inspector|Detective|Constable|Officer|Judge|Reverend|Senator|President|" +
        "Brother|Sister|Uncle|Aunt|Auntie|Aunty|Cousin|Grandma|Grandpa|Granny|King|Queen|Prince|Princess|Duke|Duchess|Count|Countess|Baron|" +
        "Father|Mother|Master|Mistress|Saint|St|Old|Young|Little|Big";
    private static readonly HashSet<string> Titles = new(TitleRe.Split('|'), StringComparer.Ordinal);
    private static readonly HashSet<string> MaleTitles = new(StringComparer.Ordinal)
    {
        "Mr", "Mister", "Sir", "Lord", "Monsieur", "Señor", "Don", "Herr", "Brother", "Uncle", "Grandpa", "King", "Prince", "Duke", "Count", "Baron", "Father", "Master",
    };
    private static readonly HashSet<string> FemaleTitles = new(StringComparer.Ordinal)
    {
        "Mrs", "Ms", "Miss", "Lady", "Dame", "Madam", "Madame", "Mademoiselle", "Señora", "Frau", "Sister", "Aunt", "Auntie", "Aunty", "Grandma", "Granny",
        "Queen", "Princess", "Duchess", "Countess", "Mother", "Mistress",
    };
    private static readonly HashSet<string> Abbreviated = new(StringComparer.Ordinal) { "Mr", "Mrs", "Ms", "Mx", "Dr", "Prof", "St" };

    // The second word of a place or a thing, not a surname: "Bow Street", "Lucas Lodge", "Good Heavens".
    private static readonly HashSet<string> PlaceWords = new(StringComparer.Ordinal)
    {
        "Street", "Road", "Lane", "Avenue", "Square", "Place", "Row", "Hill", "Park", "Hall", "House", "Lodge", "Cottage", "Manor", "Castle", "Abbey", "Court",
        "Parsonage", "Hotel", "Inn", "Arms", "Church", "Chapel", "Cathedral", "River", "Lake", "Bridge", "Island", "Islands", "Isles", "Bay", "Cove", "Sands",
        "Mountain", "Mountains", "Valley", "Forest", "Woods", "Wood", "City", "Town", "Village", "County", "Station", "Junction", "Gardens", "Garden",
        "College", "School", "University", "Society", "Company", "Office", "Department", "Bank", "Club", "Hospital", "Museum", "Theatre", "Theater",
        "Times", "Herald", "Post", "Gazette", "Chronicle", "Journal", "Lord", "Heaven", "Heavens", "God", "Day", "Eve", "Night", "Morning", "Evening",
        "Path", "Vale", "Dell", "Falls", "Springs", "Creek", "Point", "Harbor", "Harbour", "Port", "Beach", "Farm", "Gables", "Heights", "Grange",
        "Towers", "Express", "Line", "Reader", "Yard", "Infantry", "Sessions", "Indies", "Man", "Men", "Woman", "Women", "Americans", "America", "York",
        "Ocean", "Sea", "Coast", "Peninsula", "Empire", "Kingdom", "Republic", "States", "Army", "Navy", "Guard", "Guards", "War", "Age", "Party",
    };
    private static readonly HashSet<string> Calendar = new(StringComparer.Ordinal)
    {
        // Greetings and peoples, capitalised but nobody's name.
        "Hullo", "Hallo", "Halloa", "Hello", "Goodbye", "Good-bye", "Good-night", "Good-morning", "Thank-you", "Welcome", "Farewell", "Hush", "Hurrah",
        "Bravo", "Nonsense", "Indeed", "Really", "Come", "Look", "Listen", "Wait", "Stop", "Stay", "Pray", "Alas", "Bah", "Pshaw", "Tut", "Eh", "Ha", "Ho",
        "Heaven", "Heavens", "Lord", "Lor", "Jove", "Gad", "Goodness", "Gracious", "Mercy", "Darling", "Dearest", "Dear", "Sweetheart", "Honey", "Love",
        "Gentlemen", "Ladies", "Boys", "Girls", "Children", "Friends", "English", "French", "German", "Germans", "Italian", "Italians", "Spanish",
        "American", "Americans", "Indian", "Indians", "Irish", "Scottish", "Scotch", "British", "Russian", "Russians", "Chinese", "Japanese", "Greek",
        "Roman", "Dutch", "Swiss", "Turkish", "Jewish", "Catholic", "Protestant", "European", "Europeans", "Oriental", "Englishman", "Englishwoman",
        "Englishmen", "Frenchman", "Frenchwoman", "Hindu", "Moslem", "Muslim", "Christmas",
        "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday", "January", "February", "March", "April", "June", "July", "August",
        "September", "October", "November", "December", "Christmas", "Easter", "Halloween", "Thanksgiving",
    };

    // Common first names, to tell "he" from "she" when the book hasn't yet. Names used for both are left out.
    private static readonly HashSet<string> MaleNames = new((
        "James John Robert Michael William David Richard Joseph Thomas Charles Christopher Daniel Matthew Anthony Mark Donald Steven Paul Andrew Joshua " +
        "Kenneth Kevin Brian George Edward Ronald Timothy Jason Jeffrey Ryan Jacob Gary Nicholas Eric Jonathan Stephen Larry Justin Scott Brandon Benjamin " +
        "Samuel Gregory Frank Alexander Raymond Patrick Jack Dennis Jerry Tyler Aaron Jose Adam Henry Nathan Douglas Zachary Peter Kyle Walter Ethan Jeremy " +
        "Harold Keith Christian Roger Noah Gerald Carl Terry Sean Austin Arthur Lawrence Jesse Dylan Bryan Joe Billy Bruce Albert Willie Gabriel Logan Alan " +
        "Juan Wayne Roy Ralph Randy Eugene Vincent Russell Elijah Louis Bobby Philip Johnny Tom Tommy Bill Bob Jim Jimmy Mike Dave Dan Danny Ben Matt Nick " +
        "Tony Steve Fred Freddy Harry Ron Neville Percy Oliver Liam Mason Lucas Aiden Owen Luke Isaac Caleb Connor Eli Landon Adrian Julian Wyatt Sebastian " +
        "Cole Ian Evan Max Miles Leo Oscar Felix Hugo Simon Martin Victor Edgar Edmund Edwin Ernest Frederick Geoffrey Gilbert Harvey Herbert Horace Hugh " +
        "Ivan Jasper Leonard Lionel Luther Maurice Neil Nigel Norman Reginald Rupert Stanley Theodore Trevor Vernon Wilfred Cecil Cedric Clarence Cyril " +
        "Desmond Dudley Duncan Angus Alistair Rhys Colin Derek Graham Gordon Malcolm Stuart Callum Declan Finn Niall Kieran Pedro Carlos Luis Miguel Diego " +
        "Antonio Marco Giovanni Pierre Jacques Hans Karl Otto Fritz Dmitri Nikolai Sergei Boris Vladimir Ahmed Mohammed Omar Hassan Abdul Raj Ravi Sanjay " +
        "Marcus Darius Tobias Gideon Silas Ezra Atticus Tristan Dalton Nico Matthew Bartholomew Thaddeus Sherlock Fitzwilliam Dorian Basil Ned Ted Teddy " +
        "Jake Josh Greg Jeff Andy Pete Phil Rob Rick Dick Hank Gus Abe Alf Alfred Archie Bert Bernard Barney Clive Cliff Clifford Clyde Curtis Dale Darren " +
        "Dean Dominic Don Doug Earl Elliot Ellis Emmett Enoch Floyd Franklin Garrett Gavin Glenn Grant Guy Howard Humphrey Jared Jay Joel Jonas Josiah " +
        "Lance Lloyd Lewis Marvin Mitchell Morris Nathaniel Noel Perry Quentin Rex Rodney Roland Ross Rufus Seth Sidney Solomon Spencer Toby Travis Troy " +
        "Wallace Warren Wesley Winston Xavier Zeke Roderick Laurence Algernon Augustus Ambrose Barnaby Benedict Cornelius Ebenezer Ezekiel Jeremiah Mortimer").Split(' '), StringComparer.Ordinal);
    private static readonly HashSet<string> FemaleNames = new((
        "Mary Patricia Jennifer Linda Elizabeth Barbara Susan Jessica Sarah Karen Lisa Nancy Betty Margaret Sandra Kimberly Emily Donna Michelle Carol " +
        "Amanda Dorothy Melissa Deborah Stephanie Rebecca Sharon Laura Cynthia Kathleen Amy Angela Shirley Anna Brenda Pamela Emma Nicole Helen Samantha " +
        "Katherine Christine Debra Rachel Carolyn Janet Catherine Maria Heather Diane Ruth Julie Olivia Joyce Virginia Victoria Kelly Lauren Christina Joan " +
        "Evelyn Judith Megan Andrea Cheryl Hannah Jacqueline Martha Gloria Teresa Ann Sara Madison Frances Kathryn Janice Abigail Alice Julia Judy Sophia " +
        "Grace Denise Amber Doris Marilyn Danielle Beverly Isabella Theresa Diana Natalie Brittany Charlotte Marie Kayla Lori Jane Lucy Lily Lillian Ellen " +
        "Eleanor Elinor Marianne Fanny Lydia Kitty Caroline Louisa Georgiana Harriet Anne Annie Rose Daisy Violet Ivy Hazel Ruby Pearl Mabel Maud Edith " +
        "Ethel Agnes Florence Beatrice Clara Cora Dora Flora Nora Ada Ida Eva Ava Mia Zoe Chloe Ella Aria Amelia Harper Scarlett Penelope Layla Stella " +
        "Aurora Hermione Ginny Luna Molly Minerva Petunia Bella Esme Rosalie Libby Wendy Matilda Sophie Josephine Meg Beth Marilla Minnie Josie Priscilla " +
        "Gertrude Winifred Mildred Bertha Esther Irene Lois Phyllis Sylvia Vera Vivian Yvonne Zelda Edna Adele Isabel Isabelle Emily Emilia Eliza Lizzy " +
        "Lizzie Elsie Elsa Nell Nellie Polly Sally Susie Susanna Susannah Sophy Maria Mariah Miriam Naomi Leah Rebekah Tabitha Dinah Judith Bridget Brigid " +
        "Maggie Peggy Madge Marjorie Margery Kate Katie Kathy Cathy Kay Nan Nanny Tess Tessa Tilly Milly Millie Dolly Holly Hattie Hetty Betsy Bess Bessie " +
        "Becky Fiona Moira Siobhan Niamh Aoife Ingrid Astrid Greta Helga Olga Natasha Tatiana Anya Sonya Katya Irina Nina Lena Elena Carmen Rosa Lucia " +
        "Sofia Isabela Camila Valentina Gabriela Fatima Aisha Leila Yasmin Priya Anjali Mei Yuki Sakura Cecilia Cecily Celia Clarissa Cordelia Constance " +
        "Dorothea Drusilla Eugenia Felicity Georgina Gwendolen Henrietta Honoria Imogen Jemima Lavinia Letitia Lucinda Marian Millicent Octavia Olive " +
        "Ophelia Philippa Prudence Rosalind Rosamund Rowena Selina Sybil Ursula Verity Viola Winnie Jo Joanna Joanne Jenny Jill Gillian Gemma Hayley " +
        "Heidi Jade Jasmine Kirsty Lindsay Mandy Melanie Monica Paula Rita Sheila Tina Tracy Wanda Erin Caitlin Kaitlyn Brooke Paige Faith Hope Joy").Split(' '), StringComparer.Ordinal);

    // Short names that are plainly one full name: "Bill Sikes" and "William Sikes", "Lizzy" and "Elizabeth".
    private static readonly Dictionary<string, string> Nicknames = new(StringComparer.Ordinal)
    {
        ["Bill"] = "William", ["Billy"] = "William", ["Willie"] = "William", ["Tom"] = "Thomas", ["Tommy"] = "Thomas", ["Bob"] = "Robert", ["Bobby"] = "Robert",
        ["Rob"] = "Robert", ["Robbie"] = "Robert", ["Jim"] = "James", ["Jimmy"] = "James", ["Jamie"] = "James", ["Charley"] = "Charles", ["Charlie"] = "Charles",
        ["Joe"] = "Joseph", ["Joey"] = "Joseph", ["Mike"] = "Michael", ["Mikey"] = "Michael", ["Dan"] = "Daniel", ["Danny"] = "Daniel", ["Dave"] = "David",
        ["Davy"] = "David", ["Sam"] = "Samuel", ["Sammy"] = "Samuel", ["Ben"] = "Benjamin", ["Benny"] = "Benjamin", ["Fred"] = "Frederick", ["Freddy"] = "Frederick",
        ["Freddie"] = "Frederick", ["Andy"] = "Andrew", ["Tony"] = "Anthony", ["Steve"] = "Stephen", ["Pete"] = "Peter", ["Phil"] = "Philip", ["Nick"] = "Nicholas",
        ["Matt"] = "Matthew", ["Chris"] = "Christopher", ["Alex"] = "Alexander", ["Ed"] = "Edward", ["Eddie"] = "Edward", ["Ned"] = "Edward", ["Ted"] = "Edward",
        ["Teddy"] = "Edward", ["Dick"] = "Richard", ["Rick"] = "Richard", ["Ricky"] = "Richard", ["Johnny"] = "John", ["Lizzy"] = "Elizabeth", ["Lizzie"] = "Elizabeth",
        ["Liz"] = "Elizabeth", ["Eliza"] = "Elizabeth", ["Betsy"] = "Elizabeth", ["Maggie"] = "Margaret", ["Meg"] = "Margaret", ["Peggy"] = "Margaret",
        ["Becky"] = "Rebecca", ["Abby"] = "Abigail", ["Vicky"] = "Victoria", ["Susie"] = "Susan", ["Sue"] = "Susan", ["Nat"] = "Nathaniel", ["Tim"] = "Timothy",
        ["Timmy"] = "Timothy", ["Greg"] = "Gregory", ["Jeff"] = "Jeffrey", ["Josh"] = "Joshua", ["Jake"] = "Jacob", ["Will"] = "William", ["Wills"] = "William",
    };

    private const string Word = @"\p{Lu}\p{Ll}*(?:[-'’]\p{Lu}?\p{Ll}+)*";
    private const string Particle = @"(?:(?:de|da|di|du|del|della|van|von|der|le|la|al|el|bin|ibn|ben|De|Da|Di|Du|Del|Della|Van|Von|Der)\s+(?=\p{Lu}))?";
    // "Tom", "Libby Rhodes", "Mr. Bennet", "Nico de Varona": a run of up to three capitalised words, with a title in front or not.
    private static readonly Regex Phrase = new(
        $@"(?<![\p{{L}}\p{{N}}'’-])(?:({TitleRe})\b\.?\s+(?={Particle}\p{{Lu}}))?{Particle}({Word})(?:\s+(?!(?:{TitleRe})\b\.?\s+\p{{Lu}}){Particle}({Word})){{0,2}}(?![\p{{L}}\p{{N}}])",
        RegexOptions.Compiled);
    private static readonly Regex LowerWord = new(@"(?<![\p{L}'’])(\p{Ll}+)\b", RegexOptions.Compiled);
    private static readonly Regex Possessive = new(@"['’]s$|['’]$", RegexOptions.Compiled);

    /// <summary>A name as the rules write it: a title or none ("Mr." with its full stop), then its words.</summary>
    private static (string? Title, string[] Words) Split(string name)
    {
        var words = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length > 1 && Titles.Contains(words[0].TrimEnd('.')) ? (words[0].TrimEnd('.'), words[1..]) : (null, words);
    }

    private static string Join(string? title, IEnumerable<string> words) =>
        title is null ? string.Join(' ', words) : $"{title}{(Abbreviated.Contains(title) ? "." : "")} {string.Join(' ', words)}";

    private static bool IsJunk(string word) => word.Length < 2 || NotNames.Contains(word) || CommonWords.Contains(word) || Calendar.Contains(word)
        || Regex.IsMatch(word, @"['’](d|ll|re|ve|m|t)$", RegexOptions.IgnoreCase);

    /// <summary>A capitalised word that's surely not a name ("The", "However", "She").</summary>
    public static bool IsCommonWord(string word) => IsJunk(word) || Titles.Contains(word);

    /// <summary>The character a name in the text means, or null if it isn't one: "To Reina" → Reina, "Rhodes" → Libby, "Magic" → null.</summary>
    public static string? NameOf(string raw, Context ctx) => ctx.Person(raw, start: true);

    /// <summary>Tidies a name caught by a pattern: "Tom’s" → Tom, "Mr Abbott" → Mr. Abbott, "To Reina" → Reina, "Whereas" → nothing.</summary>
    /// <param name="described">The text said "the …" ("the Queen"), so a title by itself can be who it is.</param>
    private static string? Clean(string? raw, bool described = false)
    {
        if (raw is null) return null;
        var (title, all) = Split(Regex.Replace(raw.Trim().TrimEnd('-', '—', '–', ',', '.'), @"\s+", " "));
        var words = all.Select(w => Possessive.Replace(w, "")).ToList();
        // "To Reina", "Distantly Nico", "Whereas Nico": drop the words in front that aren't part of a name.
        if (title is null) while (words.Count > 1 && (IsJunk(words[0]) || Titles.Contains(words[0]))) words.RemoveAt(0);
        for (var i = 1; i < words.Count; i++) if (IsJunk(words[i])) { words.RemoveRange(i, words.Count - i); break; }
        if (words.Count == 0 || words.Any(IsJunk)) return null;
        if (title is null && words.Count == 1 && Titles.Contains(words[0]) && !described) return null;
        var name = Join(title, words);
        return name.Length is < 2 or > 40 ? null : name;
    }

    /// <summary>
    /// What the rules learn from the whole book before placing lines: which capitalised words are people, which names
    /// are one person ("Libby", "Rhodes" and "Libby Rhodes"; "Mr. Darcy" and "Darcy", but not "Mrs. Bennet" and
    /// "Mr. Bennet"), who is he or she, and in a first-person book the narrator's own name.
    /// </summary>
    public sealed class Context
    {
        /// <summary>How often each word appears in lowercase ("magic", "will"): a capitalised one is then most likely just a sentence start.</summary>
        public Dictionary<string, int> Lower { get; } = new(StringComparer.Ordinal);
        /// <summary>Capitalised words seen where a sentence doesn't start ("asked Ron", "smoke, Rhodes"), so likely names, not "Very" or "Morning".</summary>
        public Dictionary<string, int> Mid { get; } = new(StringComparer.Ordinal);
        /// <summary>How often the narration calls each character "he" or "she".</summary>
        public Dictionary<string, (int He, int She)> Pronouns { get; } = new(StringComparer.Ordinal);
        /// <summary>In a first-person book, the narrator's own name ("Spensa"): people say it to "me", and it never has a speech tag of its own.</summary>
        public string? NarratorName { get; private set; }
        /// <summary>Words the name finder model marked as people's names; null when it hasn't run on this book.</summary>
        public HashSet<string>? Persons { get; private set; }
        private Dictionary<string, bool> SurePersons { get; } = new(StringComparer.Ordinal);

        private readonly Dictionary<string, int> forms = new(StringComparer.Ordinal);     // "Mr. Bennet" → times written so
        private readonly Dictionary<string, string> canon = new(StringComparer.Ordinal);  // every way of writing someone → their one name
        private readonly Dictionary<string, char> genders = new(StringComparer.Ordinal);  // their one name → 'm' or 'f', where a title or first name tells
        private readonly Dictionary<string, (int He, int She)> wordVotes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> onlyTitled = new(StringComparer.Ordinal);   // "Colonel" → "Colonel Brandon", when he's the only one

        /// <summary>Every way of writing a name that the book ties to someone, and the one name they go by.</summary>
        public IReadOnlyDictionary<string, string> Aliases => canon;

        private bool LooksLower(string word)
        {
            if (SurePersons.GetValueOrDefault(word)) return false;
            var lower = Lower.GetValueOrDefault(word.ToLowerInvariant());
            return lower >= 2 && lower >= 2 * Math.Max(1, Mid.GetValueOrDefault(word));
        }

        /// <summary>A capitalised word that isn't a name here: mostly written in lowercase, or an "-ly" or "-ing" word that only ever starts sentences.</summary>
        private bool NotAName(string word) => IsJunk(word) || LooksLower(word)
            || (word.Length > 4 && (word.EndsWith("ly", StringComparison.Ordinal) || word.EndsWith("ing", StringComparison.Ordinal)) && Mid.GetValueOrDefault(word) == 0 && !SurePersons.GetValueOrDefault(word));

        /// <summary>Whether a name looks like a real person in this book, not a word that happened to start a sentence.</summary>
        public bool Plausible(string name)
        {
            foreach (var w in Split(name).Words)
            {
                if (IsJunk(w)) return false;
                // With the name finder's list, that decides; the capital-letter guesses are the fallback.
                // A name it missed (it doesn't know "M-Bot") still counts if the book uses it like a name, mid-sentence, a few times.
                if (Persons is not null && !Persons.Contains(w) && Mid.GetValueOrDefault(w) < 2) return false;
                // "Distantly": an adverb that only ever starts sentences. ("Emily said" is mid-sentence somewhere.)
                if (NotAName(w)) return false;
            }
            return true;
        }

        /// <summary>The book uses this name where a sentence doesn't start, so it's a name and not a first word.</summary>
        public bool Known(string name) => Split(name).Words.Any(w => Mid.ContainsKey(w)) || canon.ContainsKey(name) || forms.GetValueOrDefault(name) >= 2;

        /// <summary>The one name for a character, whichever way the text wrote it: "Rhodes" → Libby, "Mr. Sherlock Holmes" → Holmes.</summary>
        public string Canon(string name)
        {
            if (canon.TryGetValue(name, out var known)) return known;
            var (title, words) = Split(name);
            // "replied Mademoiselle", "said the Colonel": the one person the book gives that title.
            if (title is null && words.Length == 1 && onlyTitled.TryGetValue(name, out known)) return Canon(known);
            if (words.Length < 2) return name;
            if (canon.TryGetValue($"{words[0]} {words[^1]}", out known)) return known;
            // A full name the book gives once: the first name, when that's what it goes by.
            if (title is null or "Old" or "Young" or "Little" or "Big" && canon.TryGetValue(words[0], out known)) return known;
            return title is null && Mid.GetValueOrDefault(words[0]) >= 2 && !LooksLower(words[0]) ? words[0] : name;
        }

        /// <summary>A name caught by a pattern, as the character it means, or null if it isn't one: "To Reina" → Reina,
        /// "Rhodes" → Libby, "Magic" → null.</summary>
        /// <param name="start">The words began a sentence, so a first word the book mostly writes in lowercase isn't part of the name.</param>
        public string? Person(string? raw, bool start = false, bool described = false)
        {
            if (Clean(raw, described) is not { } name) return null;
            var (title, all) = Split(name);
            var words = all.ToList();
            if (title is null && start) while (words.Count > 1 && NotAName(words[0])) words.RemoveAt(0);
            for (var i = 1; i < words.Count; i++) if (NotAName(words[i]) || (title is null && Titles.Contains(words[i]))) { words.RemoveRange(i, words.Count - i); break; }
            if (words.Count > 1 && PlaceWords.Contains(words[^1])) return null;
            name = Join(title, words);
            return Plausible(name) ? Canon(name) : null;
        }

        /// <summary>'m' or 'f' when a title, a first name or the book's own he and she make it clear.</summary>
        public char? GenderOf(string name)
        {
            if (genders.TryGetValue(name, out var g)) return g;
            var (title, words) = Split(name);
            if (title is not null && MaleTitles.Contains(title)) return 'm';
            if (title is not null && FemaleTitles.Contains(title)) return 'f';
            if (title is null && MaleNames.Contains(words[0])) return 'm';
            if (title is null && FemaleNames.Contains(words[0])) return 'f';
            var (he, she) = Pronouns.GetValueOrDefault(name);
            return he + she < 2 ? null : he > she * 2 ? 'm' : she > he * 2 ? 'f' : null;
        }

        private Dictionary<string, (int He, int She)> narrated = new(StringComparer.Ordinal);
        private bool heardOnce;

        /// <summary>The "he said" and "she said" lines that turned out to be someone's: votes for he or she, on top of what
        /// the narration says. Each call replaces the last one's votes.</summary>
        public void Heard(IEnumerable<(string Who, string Pronoun)> lines)
        {
            if (!heardOnce) { narrated = new(Pronouns, StringComparer.Ordinal); heardOnce = true; }
            Pronouns.Clear();
            foreach (var (who, votes) in narrated) Pronouns[who] = votes;
            foreach (var (who, pronoun) in lines)
            {
                var (he, she) = Pronouns.GetValueOrDefault(who);
                Pronouns[who] = pronoun == "he" ? (he + 1, she) : (he, she + 1);
            }
        }

        /// <summary>Whether "he" (or "she") could be this person: false only when it's clear they're the other.</summary>
        public bool CanBe(string name, string pronoun) => GenderOf(name) switch
        {
            'm' => pronoun == "he",
            'f' => pronoun == "she",
            _ => Pronouns.GetValueOrDefault(name) is var (he, she) && (pronoun == "he" ? she <= he * 2 : he <= she * 2),
        };

        /// <summary>Is this spot the start of a sentence (so a capital letter proves nothing)?</summary>
        private static bool AtStart(string text, int index)
        {
            var i = index - 1;
            while (i >= 0 && char.IsWhiteSpace(text[i])) i--;
            if (i < 0) return true;
            var c = text[i];
            if (c is '“' or '‘' or '«' or '„' or '(' or '[') return true;
            if (c is '"' or '\'')
            {
                // A straight quote mark: opening if there's a space before it, else the end of what was said.
                if (i == 0 || char.IsWhiteSpace(text[i - 1])) return true;
                c = text[i - 1];
            }
            else if (c is '”' or '’' or '»') c = i > 0 ? text[i - 1] : '.';
            return c is '.' or '!' or '?' or '…' or ':' or '—' or '–' || (c == '-' && i > 0 && text[i - 1] == '-');
        }

        private static (string? Title, List<string> Words) Read(Match m)
        {
            var words = new List<string> { Possessive.Replace(m.Groups[2].Value, "") };
            foreach (Capture c in m.Groups[3].Captures) words.Add(Possessive.Replace(c.Value, ""));
            return (m.Groups[1].Success ? m.Groups[1].Value : null, words);
        }

        /// <param name="people">What the name finder found ("Libby Rhodes" → 3), when it has run: then only its people count as names.</param>
        public static Context Learn(IEnumerable<string> text, IReadOnlyDictionary<string, int>? people = null)
        {
            var paragraphs = text as IReadOnlyList<string> ?? text.ToList();
            var ctx = new Context();
            var full = new HashSet<(string, string)>();   // full names the name finder saw as one person
            if (people is not null)
            {
                ctx.Persons = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (name, n) in people)
                {
                    var words = name.Split(' ').Where(w => w.Length > 1 && char.IsUpper(w[0]) && !Titles.Contains(w.TrimEnd('.'))).ToList();
                    foreach (var w in words)
                    {
                        ctx.Persons.Add(w);
                        // A full name, or seen at least twice, is surely someone.
                        ctx.SurePersons.TryGetValue(w, out var sure);
                        ctx.SurePersons[w] = sure || n >= 2 || name.Contains(' ');
                    }
                    if (words.Count >= 2) full.Add((words[0], words[^1]));
                }
            }
            // First, which capitalised words also turn up where no sentence starts, and how common each word is in lowercase.
            foreach (var para in paragraphs)
            {
                foreach (Match m in LowerWord.Matches(para)) ctx.Lower[m.Value] = ctx.Lower.GetValueOrDefault(m.Value) + 1;
                foreach (Match m in Phrase.Matches(para))
                {
                    var (title, words) = Read(m);
                    var start = title is null && AtStart(para, m.Index);
                    for (var i = start ? 1 : 0; i < words.Count; i++)
                        if (!IsJunk(words[i]) && !Titles.Contains(words[i])) ctx.Mid[words[i]] = ctx.Mid.GetValueOrDefault(words[i]) + 1;
                }
            }
            // Then every way each name is written, and he or she right after a name: "Nico ran a hand through his hair".
            foreach (var para in paragraphs)
            {
                foreach (Match m in Phrase.Matches(para))
                {
                    var (title, words) = Read(m);
                    if (title is null)
                    {
                        var start = AtStart(para, m.Index);
                        while (words.Count > 0 && (IsJunk(words[0]) || Titles.Contains(words[0]) || (start && ctx.NotAName(words[0])))) { words.RemoveAt(0); start = false; }
                    }
                    for (var i = title is null ? 1 : 0; i < words.Count; i++)
                        if (IsJunk(words[i]) || ctx.LooksLower(words[i]) || (i > 0 && Titles.Contains(words[i]))) { words.RemoveRange(i, words.Count - i); break; }
                    if (words.Count == 0 || (words.Count > 1 && PlaceWords.Contains(words[^1]))) continue;
                    if (ctx.Persons is not null && words.Any(w => !ctx.Persons.Contains(w) && ctx.Mid.GetValueOrDefault(w) < 2)) continue;
                    var form = Join(title, words);
                    ctx.forms[form] = ctx.forms.GetValueOrDefault(form) + 1;
                }
                foreach (Match m in NameThenPronoun.Matches(Narration(para)))
                {
                    // Another person named in between: the pronoun could be theirs.
                    if (Capital.Matches(m.Groups[2].Value).Any(x => !IsCommonWord(x.Value))) continue;
                    var who = Possessive.Replace(m.Groups[1].Value, "");
                    var (he, she) = ctx.wordVotes.GetValueOrDefault(who);
                    ctx.wordVotes[who] = m.Groups[3].Value == "she" ? (he, she + 1) : (he + 1, she);
                }
            }
            ctx.Link(full);
            foreach (var (word, (he, she)) in ctx.wordVotes)
            {
                if (IsJunk(word) || Titles.Contains(word)) continue;
                var who = ctx.Canon(word);
                var (he2, she2) = ctx.Pronouns.GetValueOrDefault(who);
                ctx.Pronouns[who] = (he + he2, she + she2);
            }
            ctx.FindNarrator(paragraphs);
            return ctx;
        }

        private char? FirstNameGender(string first)
        {
            if (MaleNames.Contains(first)) return 'm';
            if (FemaleNames.Contains(first)) return 'f';
            var (he, she) = wordVotes.GetValueOrDefault(first);
            return he + she < 3 ? null : he > she * 3 ? 'm' : she > he * 3 ? 'f' : null;
        }

        /// <summary>Works out which ways of writing a name are the same person, and the one name each goes by.</summary>
        private void Link(HashSet<(string, string)> full)
        {
            var parent = new Dictionary<string, string>(StringComparer.Ordinal);
            string Find(string x) { while (parent.TryGetValue(x, out var p) && p != x) x = p; return x; }
            void Union(string a, string b)
            {
                parent.TryAdd(a, a); parent.TryAdd(b, b);
                var (ra, rb) = (Find(a), Find(b));
                if (ra != rb) parent[ra] = rb;
            }
            // Saints are places more often than people ("St. Paul's"); "Mrs. Alexander Spencer" is Mrs. Spencer, not an Alexander.
            var parsed = forms.Keys.Select(k => (Key: k, Name: Split(k))).Where(f => f.Name.Title is not ("Saint" or "St"))
                .Select(f => f.Name.Title is { } t && FemaleTitles.Contains(t) && f.Name.Words.Length >= 2 && MaleNames.Contains(f.Name.Words[0]) ? (f.Key, Name: (f.Name.Title, Words: f.Name.Words[^1..])) : f).ToList();
            foreach (var (key, _) in parsed) parent[key] = key;
            foreach (var byTitle in parsed.Where(f => f.Name.Title is not null && forms[f.Key] >= 2).GroupBy(f => f.Name.Title!, StringComparer.Ordinal))
                if (byTitle.Select(f => f.Name.Words[^1]).Distinct(StringComparer.Ordinal).Count() == 1 && byTitle.Key is not ("Old" or "Young" or "Little" or "Big"))
                    onlyTitled[byTitle.Key] = byTitle.OrderByDescending(f => forms[f.Key]).First().Key;
            int Alone(string word) => forms.GetValueOrDefault(word);

            // Full names: "Libby Rhodes", seen at least twice (or once by the name finder), with a first name the book also uses mid-sentence.
            var pairs = new Dictionary<(string First, string Last), int>();
            foreach (var (key, (_, words)) in parsed)
                if (words.Length >= 2) pairs[(words[0], words[^1])] = pairs.GetValueOrDefault((words[0], words[^1])) + forms[key];
            var byLast = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var byFirst = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (var ((first, last), n) in pairs)
            {
                // Seen once is enough for a surname the book rarely uses; "…to the Lilas Brett ordered…" must not rename Brett.
                if (n < 2 && !full.Contains((first, last)) && Alone(last) >= 10) continue;
                if (!Mid.ContainsKey(first) || NotAName(first) || NotAName(last) || first == last) continue;
                (byLast.TryGetValue(last, out var f) ? f : byLast[last] = new(StringComparer.Ordinal)).Add(first);
                (byFirst.TryGetValue(first, out var l) ? l : byFirst[first] = new(StringComparer.Ordinal)).Add(last);
            }
            // The one first name that goes with a surname ("Bill" and "William" count as one), or null.
            string? Single(HashSet<string>? firsts) => firsts?.Count == 1 ? firsts.First() : null;
            var titleOfPair = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (key, (title, words)) in parsed)
            {
                if (words.Length < 2 || !byLast.TryGetValue(words[^1], out var firsts) || !firsts.Contains(words[0])) continue;
                var pair = $"{words[0]} {words[^1]}";
                Union(key, pair);
                if (title is not null && (MaleTitles.Contains(title) || FemaleTitles.Contains(title))) titleOfPair[pair] = title;
                if (byFirst[words[0]].Count == 1 && !byLast.ContainsKey(words[0])) Union(pair, words[0]);
            }

            // Titles: "Miss Elizabeth" is Elizabeth; "Mr. Hall" and "Mrs. Hall" are two people, and plain "Hall" is the man.
            var titled = parsed.Where(f => f.Name.Title is not null && f.Name.Words.Length == 1).GroupBy(f => f.Name.Words[0], StringComparer.Ordinal);
            var hasTitle = new HashSet<string>(StringComparer.Ordinal);
            foreach (var group in titled)
            {
                var word = group.Key;
                hasTitle.Add(word);
                var list = group.OrderByDescending(f => forms[f.Key]).ToList();
                if (byFirst.ContainsKey(word) && !byLast.ContainsKey(word)) { foreach (var f in list) Union(f.Key, word); continue; }
                var male = list.Where(f => MaleTitles.Contains(f.Name.Title!)).ToList();
                var female = list.Where(f => FemaleTitles.Contains(f.Name.Title!)).ToList();
                var other = list.Where(f => !MaleTitles.Contains(f.Name.Title!) && !FemaleTitles.Contains(f.Name.Title!)).ToList();
                var firsts = byLast.GetValueOrDefault(word);
                var only = Single(firsts);
                var gender = only is null ? null : titleOfPair.TryGetValue($"{only} {word}", out var t) ? (MaleTitles.Contains(t) ? 'm' : 'f') : FirstNameGender(only);
                string? owner = null;   // who the bare surname means
                if (male.Count > 0 || (other.Count > 0 && female.Count == 0))
                {
                    // "Mr. Holmes", "Dr. Watson", "Captain Morstan": one man, and "Sherlock Holmes" is him unless Sherlock is a she.
                    var men = male.Concat(other).ToList();
                    owner = men[0].Key;
                    foreach (var f in men.Skip(1)) Union(f.Key, owner);
                    if (only is not null && gender != 'f') Union($"{only} {word}", owner);
                    else if (only is not null && female.Count == 1) Union($"{only} {word}", female[0].Key);
                }
                else if (only is not null)
                {
                    owner = $"{only} {word}";
                    // "Miss Morstan" is Mary Morstan when Mary is a she; then "Captain Morstan" is someone else.
                    if (female.Count == 1 && gender == 'f') Union(female[0].Key, owner);
                    else if (female.Count == 1 && gender is null && other.Count == 0) Union(female[0].Key, owner);
                    else if (gender == 'm') foreach (var f in other) Union(f.Key, owner);
                }
                else if (list.Count == 1) owner = list[0].Key;
                else if (other.Count > 0) { owner = other[0].Key; foreach (var f in other.Skip(1)) Union(f.Key, owner); }
                if (owner is not null) Union(word, owner);
            }
            // No titles in play: "Rhodes" is Libby Rhodes, unless there are two Rhodeses.
            foreach (var (last, firsts) in byLast)
                if (!hasTitle.Contains(last) && Single(firsts) is { } one && !byFirst.ContainsKey(last)) Union(last, $"{one} {last}");
            // "Lizzy" when the book has an Elizabeth: one person, unless both come with surnames of their own
            // ("Tom Bertram" is not his father "Sir Thomas Bertram").
            foreach (var (nick, whole) in Nicknames)
            {
                if (Alone(nick) < 2 || Alone(whole) < 2 || NotAName(nick)) continue;
                if (byFirst.ContainsKey(nick) && byFirst.ContainsKey(whole)) continue;
                if (hasTitle.Contains(whole) || hasTitle.Contains(nick)) continue;
                Union(nick, whole);
            }

            foreach (var group in parent.Keys.GroupBy(Find, StringComparer.Ordinal))
            {
                var members = group.ToList();
                if (members.Count == 1) continue;
                int Times(string k) => forms.GetValueOrDefault(k);
                var shorts = members.Where(k => Split(k).Words.Length == 1).ToList();
                var top = (shorts.Count > 0 ? shorts : members).OrderByDescending(Times).ThenBy(k => k.Length).ThenBy(k => k, StringComparer.Ordinal).First();
                // The first name, when the book uses it on its own a fair amount; otherwise what it calls them most.
                var first = shorts.Where(k => Split(k).Title is null && byFirst.ContainsKey(k)).OrderByDescending(Times).FirstOrDefault();
                var name = first is not null && Times(first) >= 1 && Times(first) * 4 >= Times(top) ? first : top;
                var gender = (char?)null;
                var clash = false;
                foreach (var k in members)
                {
                    canon[k] = name;
                    var (title, words) = Split(k);
                    var g = title is not null && MaleTitles.Contains(title) ? 'm' : title is not null && FemaleTitles.Contains(title) ? 'f'
                        : title is null && byFirst.ContainsKey(words[0]) ? FirstNameGender(words[0]) : null;
                    if (g is null) continue;
                    if (gender is not null && gender != g) clash = true;
                    gender = g;
                }
                if (gender is { } sure && !clash) genders[name] = sure;
            }
        }

        /// <summary>The book is told by an "I" who speaks ("I said").</summary>
        public bool FirstPerson { get; private set; }
        private readonly Dictionary<string, int> tagCounts = new(StringComparer.Ordinal);
        private int tagTotal;

        /// <summary>Someone who talks or is talked to somewhere in the book, or whose name says he or she: a person, not a place.</summary>
        public bool IsPerson(string name) => tagCounts.ContainsKey(name) || called.Contains(name) || GenderOf(name) is not null;
        private readonly HashSet<string> called = new(StringComparer.Ordinal);

        /// <summary>How much of the book's tagged speech is this character's, from 0 to 1.</summary>
        public double Share(string name) => tagTotal == 0 ? 0 : tagCounts.GetValueOrDefault(name) / (double)tagTotal;

        /// <summary>A first-person book's narrator: the name people call out most that never has a speech tag of its own.</summary>
        private void FindNarrator(IReadOnlyList<string> paragraphs)
        {
            int firstTags = 0, allTags = 0;
            var tagged = tagCounts;
            var calledOut = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var para in paragraphs)
            {
                var spans = Dialogue.Quotes(para);
                for (var i = 0; i < spans.Count; i++)
                {
                    var after = para[spans[i].End..(i + 1 < spans.Count ? spans[i + 1].Start : para.Length)];
                    if (FirstTagAfter.IsMatch(after)) { firstTags++; allTags++; }
                    else if (TagAfter.Match(after) is { Success: true } t1 && Person(t1.Groups[1].Value) is { } n1) { tagged[n1] = tagged.GetValueOrDefault(n1) + 1; allTags++; }
                    else if (TagAfterName.Match(after) is { Success: true } t2 && Person(t2.Groups[1].Value) is { } n2) { tagged[n2] = tagged.GetValueOrDefault(n2) + 1; allTags++; }
                    else if (PronounTag.IsMatch(after)) allTags++;
                    if (Vocative.Match(para[spans[i].Start..spans[i].End]) is { Success: true } v && Person(v.Groups[1].Success ? v.Groups[1].Value : v.Groups[2].Value) is { } to)
                        calledOut[to] = calledOut.GetValueOrDefault(to) + 1;
                }
            }
            tagTotal = tagCounts.Values.Sum();
            called.UnionWith(calledOut.Keys);
            FirstPerson = firstTags > 0 && firstTags >= allTags / 10;
            if (FirstPerson)
                NarratorName = calledOut.Where(kv => !tagged.ContainsKey(kv.Key)).OrderByDescending(kv => kv.Value).Select(kv => kv.Key).FirstOrDefault();
        }
    }
}
