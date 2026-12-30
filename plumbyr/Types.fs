namespace WindowsCleaner

open System

type CleanCategory = 
    | SystemTemporary
    | BrowserCache
    | DevelopmentTools
    | GamingCache
    | WindowsLogs
    | ApplicationCache
    | UserTemporary
    | UpdateCache
    | PrivacyData

type CleanStats = {
    mutable BytesFreed: uint64
    mutable FilesDeleted: int
    mutable FoldersDeleted: int
    mutable Errors: int
    mutable Warnings: int
}

/// An app that holds and rewrites a cleanup group's files while it runs, so the group is
/// skipped until the app is closed. Processes are names without ".exe".
type CloseFirst = {
    App: string
    Processes: string list
}

type CleanTarget = {
    Name: string
    Path: string
    IsRecursive: bool
    DeleteFolder: bool
    Category: CleanCategory
    EstimatedSize: string
    Description: string
    NeedsAdmin: bool
    SourceFile: string
    /// Never selected for the user: cleaning it costs a long re-download, a rebuild, a
    /// re-index or recovery data such as rollback files, which its description spells out.
    CheckFirst: bool
    CloseFirst: CloseFirst option
}

type ScanTargetResult = {
    Target: CleanTarget
    Exists: bool
    EstimatedBytes: uint64
    FileCount: int
    FolderCount: int
    Error: string option
}

// Cleanup rule files, as RuleLoader.parseRules reads them.
type JsonTarget = {
    path: string option
    subcategory: string option
    description: string option
    needsAdmin: bool option
    checkFirst: bool option
}

type JsonCloseFirst = {
    app: string option
    processes: string[] option
}

type JsonApp = {
    name: string option
    paths: string[] option
    description: string option
    childSubdir: string option
    checkFirst: bool option
    closeFirst: JsonCloseFirst option
}

type ChromiumCacheDirs = {
    cache: string option
    codeCache: string option
    gpuCache: string option
    serviceWorker: string option
}

type ChromiumBrowser = {
    key: string option
    basePath: string option
    /// A second folder laid out like basePath, for browsers that keep their caches apart from the profile.
    cacheBase: string option
    /// Opera's older versions keep the profile in basePath itself, not in Default or Profile N.
    profileAtBase: bool option
}

type FirefoxConfig = {
    cache: string option
}

type FirefoxFork = {
    key: string option
    cache: string option
}

type SharedDbFileSets = {
    chromium: string[] option
    firefox: string[] option
}

type DatabaseTarget = {
    label: string option
    basePath: string option
    /// A single string in the file, often an alias such as "$chromium", is read as one entry.
    dbFiles: string[] option
    multiProfile: bool option
    description: string option
}

type RulesFile = {
    ruleType: string option
    cleanTargets: JsonTarget[] option
    singleFileTargets: JsonTarget[] option
    apps: JsonApp[] option
    chromiumCacheDirs: ChromiumCacheDirs option
    chromium: ChromiumBrowser[] option
    firefox: FirefoxConfig option
    firefoxForks: FirefoxFork[] option
    libraries: string[] option
    redistPatterns: string[] option
    sharedDbFileSets: SharedDbFileSets option
    targets: DatabaseTarget[] option
    protectedEventLogs: string[] option
}

type AggregatedStats = {
    TotalBytesFreed: uint64
    TotalFilesDeleted: int
    TotalFoldersDeleted: int
    TotalErrors: int
    TotalWarnings: int
    SessionCount: int
}

type CleaningSession = {
    Timestamp: DateTime
    BytesFreed: uint64
    FilesDeleted: int
    FoldersDeleted: int
    Errors: int
    Warnings: int
}

type SelectionState = {
    SelectedTargets: CleanTarget list
    SelectedCategories: CleanCategory list
    QuickSelectAll: bool
    QuickSelectSystem: bool
    QuickSelectBrowser: bool
    QuickSelectGaming: bool
}
