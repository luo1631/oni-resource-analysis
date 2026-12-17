# U60, Chinese fixture with one discovered world. Match native food notes with mod events between two nights.
param([Parameter(Mandatory)][string]$Directory)
$ErrorActionPreference='Stop'
$game=@{}
$mod=@{}
foreach ($line in Get-Content -LiteralPath (Join-Path $Directory 'truth.txt')) {
    $cells=$line -split "`t"
    if($cells[0] -eq 'FOOD'){
        $label=$cells[1]
        $kind=if ($label -match '被食用') {'进食'} elseif ($label -match '腐烂') {'腐烂'} elseif ($label -match '收获') {'收获'} elseif ($label -match '宰杀') {'动物掉落'} else {throw $label}
        $game[$kind]+=[double]$cells[2]/1000
    }
    if($cells[0] -eq 'MOD' -and $cells[1] -in '1','3' -and $cells[3] -eq 'Calories'){
        $kind=switch -Regex ($cells[5]) {
            'CrewMeal' {'进食'}
            'SpoilageInput' {'腐烂'}
            'Harvest' {'收获'}
            'CritterDrop' {'动物掉落'}
            'Fabricated' {'加工转换'}
            'Transformed' {'其他转化'}
            default {throw $line}
        }
        $sign=if($cells[1] -eq '1'){-1}else{1}
        $mod[$kind]+=$sign*[double]$cells[4]
    }
}
$rows=foreach($kind in '收获','动物掉落','腐烂','进食','加工转换','其他转化'){
    $g=[double]$game[$kind]
    $m=[double]$mod[$kind]
    [pscustomobject]@{事件=$kind;原生日报净计入=[Math]::Round($g,5);模组净计入=[Math]::Round($m,5);差额=[Math]::Round($m-$g,5)}
}
$net= & (Join-Path $PSScriptRoot 'CompareClocks.ps1') -Directory $Directory | Where-Object { $_.frames -eq '1,3' -and $_.resource -eq 'Calories' }
if(!$net -or [Math]::Abs(($rows | Measure-Object 原生日报净计入 -Sum).Sum-$net.netGame) -gt 0.01 -or
   [Math]::Abs(($rows | Measure-Object 模组净计入 -Sum).Sum-$net.netMod) -gt 0.01){throw 'Totals do not reconcile'}
$rows
