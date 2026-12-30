namespace Platform.Contracts

[<AutoOpen>]
module internal ClefQuotationsShim =
    type Expr<'T> = Microsoft.FSharp.Quotations.Expr<'T>
