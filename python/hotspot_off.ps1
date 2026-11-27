$py = if ($env:HICAR_PYTHON) { $env:HICAR_PYTHON } else { 'python' }
& $py (Join-Path $PSScriptRoot 'hotspot_off.py')
