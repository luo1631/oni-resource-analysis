# Compare two cumulative counters on the exact same frames. Sum all simulated worlds, including undiscovered ones.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Directory)
$ErrorActionPreference='Stop'
$rows=Get-Content -LiteralPath (Join-Path $Directory 'truth.txt') | ForEach-Object { ,($_ -split "`t") }
$marks=@($rows | Where-Object { $_[0] -eq 'MARK' })
if ($marks.Count -ne 5 -or (($marks|ForEach-Object { $_[1] }) -join '') -ne '01234') {throw 'Expected five boundaries'}
$totals=@{}
foreach ($row in $rows) {
    if ($row[0] -notin 'MOD','GAME') {continue}
    $stage=$row[1]
    if ($row[0] -eq 'GAME') {
        $factor=if ($row[3] -eq 'OxygenCreated'){1}else{1000}
        $prod=[double]$row[4]/$factor
        $use=-[double]$row[5]/$factor
        $name=$row[3].Replace('Created','')
        if($name -eq 'EnergyWasted'){$name='Loss'}
    }else{
        $name=if($row[5] -eq 'PowerLoss'){'Loss'}else{$row[3]}
        $prod=[Math]::Max(0.0,[double]$row[4])
        $use=[Math]::Max(0.0,-[double]$row[4])
    }
    $id="$($row[0]).$stage.$name"
    $totals["$id.+"]+=$prod
    $totals["$id.-"]+=$use
}
foreach ($span in '1,3','2,4','0,1','1,2','2,3','3,4') {
    $start,$end=$span.Split(',')
    $seconds=600*([int]$marks[$end][2]-[int]$marks[$start][2])+[double]$marks[$end][3]-[double]$marks[$start][3]
    foreach($name in 'Oxygen','Calories','Energy','Loss') {
        $line=[ordered]@{frames=$span;seconds=[Math]::Round($seconds,3);resource=$name}
        foreach($side in 'GAME','MOD'){
            foreach($sign in '+','-'){
                $raw=[double]$totals["$side.$end.$name.$sign"]-[double]$totals["$side.$start.$name.$sign"]
                $line["$side$sign"]=[Math]::Round($raw,5)
            }
        }
        $line['netGame']=[Math]::Round($line['GAME+']-$line['GAME-'],5)
        $line['netMod']=[Math]::Round($line['MOD+']-$line['MOD-'],5)
        [pscustomobject]$line
    }
}
