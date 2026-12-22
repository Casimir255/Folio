namespace Folio.Web.Services;

public class FolioOptions
{
    public const string Section = "Folio";

    /// <summary>Folder for the database, book files and covers.</summary>
    public string DataPath { get; set; } = "data";

    /// <summary>When false, only the first account can be created; after that, sign-up is closed.</summary>
    public bool AllowRegistration { get; set; } = false;

    /// <summary>Largest accepted upload, in megabytes.</summary>
    public int MaxUploadMb { get; set; } = 200;

    /// <summary>Mail server for password reset emails. Optional.</summary>
    public SmtpOptions Smtp { get; set; } = new();

    public BackupOptions Backups { get; set; } = new();

    public TtsOptions Tts { get; set; } = new();

    public AiOptions Ai { get; set; } = new();
}

/// <summary>
/// The local AI model that runs inside Folio (LLamaSharp, llama.cpp under the hood). Nothing goes to the cloud.
/// </summary>
public class AiOptions
{
    /// <summary>Off until an admin turns it on; the admin page can change it.</summary>
    public bool Enabled { get; set; } = false;
    /// <summary>Where to download the model (a GGUF file) the first time. Any https address.</summary>
    public string ModelUrl { get; set; } = "https://huggingface.co/Qwen/Qwen2.5-1.5B-Instruct-GGUF/resolve/main/qwen2.5-1.5b-instruct-q4_k_m.gguf";
    /// <summary>How much text the model looks at at once, in tokens.</summary>
    public int ContextSize { get; set; } = 4096;
    /// <summary>Model layers to put on the GPU. 0 runs on the CPU only; needs a GPU build of LLamaSharp to help.</summary>
    public int GpuLayers { get; set; } = 0;
    /// <summary>CPU threads for the model. 0 lets Folio choose.</summary>
    public int Threads { get; set; } = 0;
    /// <summary>A small embedding model (GGUF) for search by meaning and "More like this".</summary>
    public string EmbedModelUrl { get; set; } = "https://huggingface.co/CompendiumLabs/bge-small-en-v1.5-gguf/resolve/main/bge-small-en-v1.5-q8_0.gguf";
    /// <summary>A Hugging Face model with a quantized ONNX named-entity model, for finding character names.</summary>
    public string NameModelUrl { get; set; } = "https://huggingface.co/Xenova/bert-base-NER";
    /// <summary>Also summarize every new book right away, not just the books people are reading.</summary>
    public bool SummarizeOnAdd { get; set; } = false;
}

public class TtsOptions
{
    /// <summary>Base address of a Kokoro-FastAPI server, e.g. http://kokoro:8880. Empty turns server narration off.</summary>
    public string? KokoroUrl { get; set; }
    /// <summary>Voice used until a reader picks one.</summary>
    public string DefaultVoice { get; set; } = "af_heart";
    /// <summary>Space for cached narration audio before the oldest is removed.</summary>
    public int CacheMb { get; set; } = 1024;
    /// <summary>How many paragraphs Kokoro works on at once.</summary>
    public int MaxConcurrent { get; set; } = 2;
}

public class BackupOptions
{
    /// <summary>Hours between automatic database backups; 0 turns them off.</summary>
    public int IntervalHours { get; set; } = 24;
    /// <summary>How many automatic backups to keep.</summary>
    public int Keep { get; set; } = 14;
}
